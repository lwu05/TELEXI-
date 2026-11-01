using System.Security.Cryptography;
using System.Text;

namespace Telexi.Services;

public sealed record DriverReferral(Guid Id, Guid SourceDriverId, string SourceName,
    Guid TargetDriverId, string TargetName, DateTimeOffset RequestedAt, DateTimeOffset StageStartedAt,
    DateTimeOffset? InvitedAt = null, DateTimeOffset? AcceptedAt = null);
public enum CustomerCancellationResult { Cancelled, AlreadyCancelled, Assigned, NotFound }
public enum DriverTripAction { Eta5, Eta10, Eta15, PickedUp, Completed }
public sealed record DriverActivityStat(Guid DriverId, string Name, int Accepted, int Released,
    int Completed, int Introduced, int Converted);

public static class BookingWorkflowRules
{
    // Scheduled trips remain dispatchable through their pickup day, even if booked weeks earlier.
    public static bool IsDispatchOpen(DateTimeOffset stage, DateTimeOffset? pickup, DateTimeOffset now) =>
        (pickup > stage ? pickup.Value : stage) >= now.AddHours(-24);

    public static string State(BookingDispatchStatus? status) => status?.CancelledAt is not null ? "cancelled"
        : status?.Assignment?.CompletedAt is not null ? "completed"
        : status?.Assignment?.PickedUpAt is not null ? "ontrip"
        : status?.Assignment is not null ? "assigned" : "waiting";

    public static bool NeedsAttention(BookingDispatchStatus status, DateTimeOffset now) =>
        status.CancelledAt is null && IsDispatchOpen(status.WaitingSince, status.PickupTime, now)
        && (status.Assignment is null || status.Assignment.ContactedAt is null
            && status.Assignment.PickedUpAt is null && status.Assignment.CompletedAt is null);

    public static bool MatchesFilter(BookingDispatchStatus? status, string filter, DateTimeOffset now) => filter switch
    {
        "attention" => status is not null && NeedsAttention(status, now),
        "waiting" => State(status) == "waiting",
        "uncontacted" => State(status) == "assigned" && status?.Assignment?.ContactedAt is null,
        "reassigning" => State(status) == "waiting" && status?.PreviousAssignments.Count > 0,
        "ontrip" => State(status) == "ontrip",
        "completed" => State(status) == "completed",
        "cancelled" => State(status) == "cancelled",
        _ => true
    };
}

public sealed partial class EncryptedBookingStatusStore
{
    public IReadOnlyDictionary<string, BookingDispatchStatus> GetAllDispatchesForAdmin()
    {
        lock (_sync) return _entries.ToDictionary(item => item.Key, item => ToDispatchStatus(item.Value), StringComparer.Ordinal);
    }

    public IReadOnlySet<Guid> GetBusyDriverIds()
    {
        lock (_sync) return _entries.Values.Where(entry => ReservesDriver(entry, _time.GetUtcNow()))
            .Select(entry => entry.Assignment!.DriverId).ToHashSet();
    }

    // Older assignments have no progress tracking; importing history must not reserve a car forever.
    private static bool ReservesDriver(Entry entry, DateTimeOffset now) =>
        entry.CancelledAt is null && entry.Assignment is { ProgressTracked: true, CompletedAt: null } assignment
        && (assignment.PickedUpAt is not null || entry.PickupTime is null || entry.PickupTime <= now.AddMinutes(30));

    private bool IsBusy(Guid driverId, DateTimeOffset now, string? exceptCode = null) =>
        _entries.Values.Any(entry => entry.Code != exceptCode && entry.Assignment?.DriverId == driverId
            && ReservesDriver(entry, now));

    public DispatchActionResult TryProgress(string code, Guid driverId, DriverTripAction action)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry)) return DispatchActionResult.NotFound;
            if (entry.Assignment is not { } assignment || assignment.DriverId != driverId)
                return DispatchActionResult.NotYours;
            if (assignment.CompletedAt is not null)
                return action == DriverTripAction.Completed ? DispatchActionResult.AlreadyDone : DispatchActionResult.InvalidState;
            var now = _time.GetUtcNow();
            if (action == DriverTripAction.PickedUp)
            {
                if (assignment.PickedUpAt is not null) return DispatchActionResult.AlreadyDone;
                if (IsBusy(driverId, now, code)) return DispatchActionResult.DriverBusy;
                assignment = assignment with { PickedUpAt = now, ProgressTracked = true };
            }
            else if (action == DriverTripAction.Completed)
            {
                if (assignment.PickedUpAt is null) return DispatchActionResult.InvalidState;
                assignment = assignment with { CompletedAt = now, ProgressTracked = true };
            }
            else
            {
                if (assignment.PickedUpAt is not null) return DispatchActionResult.InvalidState;
                var minutes = action switch { DriverTripAction.Eta5 => 5, DriverTripAction.Eta10 => 10,
                    DriverTripAction.Eta15 => 15, _ => 0 };
                if (minutes == 0) return DispatchActionResult.InvalidState;
                assignment = assignment with { ArrivingAt = now.AddMinutes(minutes), EtaMinutes = minutes };
            }
            Commit(code, entry with { Assignment = assignment });
            return DispatchActionResult.Updated;
        }
    }

    public CustomerCancellationResult TryCancelByCustomer(string code, string? token)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry) || token is null || token.Length != 43
                || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(entry.TokenHash),
                    SHA256.HashData(Encoding.ASCII.GetBytes(token)))) return CustomerCancellationResult.NotFound;
            if (entry.CancelledAt is not null) return CustomerCancellationResult.AlreadyCancelled;
            if (entry.Assignment is not null) return CustomerCancellationResult.Assigned;
            Commit(code, entry with { CancelledAt = _time.GetUtcNow(), SevenSeatPending = false });
            return CustomerCancellationResult.Cancelled;
        }
    }

    public IReadOnlyList<string> GetOpenSevenSeatCodes()
    {
        lock (_sync) return _entries.Values.Where(entry => entry.ServiceType == "7-seater"
                && entry.CancelledAt is null && entry.Assignment is null
                && IsDispatchOpen(entry, _time.GetUtcNow()))
            .OrderByDescending(entry => entry.LastReleaseAt ?? entry.CreatedAt).Take(20).Select(entry => entry.Code).ToArray();
    }

    public bool IsOpenSevenSeat(string code)
    {
        lock (_sync) return _entries.TryGetValue(code, out var entry) && entry.ServiceType == "7-seater"
            && entry.CancelledAt is null && entry.Assignment is null
            && IsDispatchOpen(entry, _time.GetUtcNow());
    }

    public (DispatchActionResult Result, DriverReferral? Referral) TryCreateReferral(string code,
        DriverRecipient source, DriverRecipient target)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry)) return (DispatchActionResult.NotFound, null);
            if (entry.CancelledAt is not null || entry.Assignment is not null || entry.ServiceType != "7-seater"
                || !IsDispatchOpen(entry, _time.GetUtcNow()))
                return (DispatchActionResult.InvalidState, null);
            if (!source.Active || source.Id == target.Id || !DriverDispatchRules.CanServe("7-seater", target)
                || (entry.PreviousAssignments ?? []).Any(driver => driver.DriverId == target.Id))
                return (DispatchActionResult.NotYours, null);
            if (IsBusy(target.Id, _time.GetUtcNow())) return (DispatchActionResult.DriverBusy, null);
            var stage = entry.LastReleaseAt ?? entry.CreatedAt;
            var referrals = entry.Referrals ?? [];
            var existing = referrals.FirstOrDefault(item => item.TargetDriverId == target.Id && item.StageStartedAt == stage);
            if (existing is not null) return (DispatchActionResult.AlreadyDone, existing);
            if (referrals.Count(item => item.StageStartedAt == stage) >= 20)
                return (DispatchActionResult.InvalidState, null);
            var referral = new DriverReferral(Guid.NewGuid(), source.Id, source.Name, target.Id, target.Name,
                _time.GetUtcNow(), stage);
            Commit(code, entry with { Referrals = referrals.Append(referral).ToArray() });
            return (DispatchActionResult.Updated, referral);
        }
    }

    public void MarkReferralInvited(string code, Guid referralId)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry)) return;
            var referrals = entry.Referrals ?? [];
            if (!referrals.Any(item => item.Id == referralId && item.InvitedAt is null)) return;
            Commit(code, entry with { Referrals = referrals.Select(item => item.Id == referralId
                ? item with { InvitedAt = _time.GetUtcNow() } : item).ToArray() });
        }
    }

    public IReadOnlyList<DriverActivityStat> GetDriverStatistics()
    {
        lock (_sync)
        {
            var assignments = _entries.Values.SelectMany(entry => (entry.PreviousAssignments ?? [])
                .Concat(entry.Assignment is { } current ? [current] : [])).ToArray();
            var referrals = _entries.Values.SelectMany(entry => entry.Referrals ?? []).ToArray();
            return assignments.Select(driver => driver.DriverId).Concat(referrals.Select(item => item.SourceDriverId))
                .Distinct().Select(id => new DriverActivityStat(id,
                    assignments.Where(driver => driver.DriverId == id).OrderByDescending(driver => driver.AcceptedAt)
                        .FirstOrDefault()?.Name ?? referrals.Last(item => item.SourceDriverId == id).SourceName,
                    assignments.Count(driver => driver.DriverId == id),
                    assignments.Count(driver => driver.DriverId == id && driver.ReleasedAt is not null),
                    assignments.Count(driver => driver.DriverId == id && driver.CompletedAt is not null),
                    referrals.Count(item => item.SourceDriverId == id),
                    referrals.Count(item => item.SourceDriverId == id && item.AcceptedAt is not null)))
                .OrderByDescending(item => item.Accepted).ThenBy(item => item.Name).ToArray();
        }
    }

    private void Commit(string code, Entry entry)
    {
        var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal) { [code] = entry };
        Save(updated);
        _entries = updated;
    }
}
