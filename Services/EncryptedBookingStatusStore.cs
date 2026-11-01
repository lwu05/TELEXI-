using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Telexi.Services;

public sealed record DriverAssignment(Guid DriverId, string Name, string VehicleType,
    string LicensePlate, DateTimeOffset AcceptedAt, string? PhoneNumber = null,
    DateTimeOffset? ContactedAt = null, DateTimeOffset? ReleasedAt = null, int? SeatCount = null,
    DateTimeOffset? ArrivingAt = null, int? EtaMinutes = null, DateTimeOffset? PickedUpAt = null,
    DateTimeOffset? CompletedAt = null, Guid? ReferredByDriverId = null, string? ReferredByName = null,
    Guid? ReferralId = null, bool ProgressTracked = false);
public sealed record BookingDispatchStatus(DriverAssignment? Assignment,
    IReadOnlyList<DriverAssignment> PreviousAssignments, DateTimeOffset WaitingSince,
    DateTimeOffset? EscalatedAt, DateTimeOffset? FourSeatPriorityUntil = null,
    DateTimeOffset? CancelledAt = null, IReadOnlyList<DriverReferral>? Referrals = null,
    DateTimeOffset? PickupTime = null, InitialNotificationSummary? InitialNotification = null);
public sealed record TelegramBookingMessage(string ChatId, int MessageId, bool HasAcceptButton = true);
public enum BookingClaimResult { Accepted, AlreadyYours, AlreadyTaken, NotEligible, NotFound, FourSeatPriority, Cancelled, DriverBusy, Completed }
public enum DispatchActionResult { Updated, AlreadyDone, NotYours, NotFound, InvalidState, DriverBusy }
public enum DispatchAlertKind { NoDriver, NoContact }
public sealed record DispatchAlert(string Code, DispatchAlertKind Kind, DateTimeOffset StageStartedAt,
    string? DriverName);
public sealed record PendingSevenSeatDispatch(string Code, DateTimeOffset OpensAt,
    IReadOnlySet<Guid> ExcludedDriverIds, IReadOnlySet<Guid> NotifiedDriverIds);

public sealed partial class EncryptedBookingStatusStore
{
    private sealed record Entry(string Code, string TokenHash, string ServiceType,
        DateTimeOffset CreatedAt, DriverAssignment? Assignment,
        TelegramBookingMessage[]? DriverMessages = null,
        DriverAssignment[]? PreviousAssignments = null, DateTimeOffset? LastReleaseAt = null,
        DateTimeOffset? EscalatedAt = null, DateTimeOffset? SevenSeatOpenAt = null,
        bool SevenSeatPending = false, Guid[]? NotifiedSevenSeatIds = null,
        DateTimeOffset? CancelledAt = null, DriverReferral[]? Referrals = null,
        DateTimeOffset? PickupTime = null, Guid[]? AttemptedSevenSeatIds = null,
        bool InitialNotificationQueued = false, InitialNotificationJob? InitialNotification = null);

    private readonly byte[] _key;
    private readonly string _path;
    private readonly string _recordsDirectory;
    private sealed record StoredEntry(string Code, Entry? Value);
    private readonly object _sync = new();
    private Dictionary<string, Entry> _entries;
    private readonly TimeProvider _time;

    public EncryptedBookingStatusStore(IConfiguration configuration, IWebHostEnvironment environment,
        TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _key = Convert.FromBase64String(configuration["Security:DataKey"]
            ?? throw new InvalidOperationException("Security:DataKey is required."));
        if (_key.Length != 32) throw new InvalidOperationException("Security:DataKey must contain 32 bytes.");

        var directory = PrivateDataDirectory.Resolve(configuration, environment);
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "booking-statuses.json.enc");
        _entries = File.Exists(_path)
            ? EncryptedFile.Read<Dictionary<string, Entry>>(_path, _key) : new(StringComparer.Ordinal);
        // Keep the old snapshot readable; subsequent changes replace only one encrypted record.
        _recordsDirectory = Path.Combine(directory, "booking-statuses");
        Directory.CreateDirectory(_recordsDirectory);
        foreach (var path in Directory.EnumerateFiles(_recordsDirectory, "*.enc"))
        {
            var stored = EncryptedFile.Read<StoredEntry>(path, _key);
            if (Path.GetFileName(path) != RecordName(stored.Code)
                || stored.Value is not null && stored.Value.Code != stored.Code)
                throw new InvalidDataException("Booking status data is damaged.");
            if (stored.Value is null) _entries.Remove(stored.Code);
            else _entries[stored.Code] = stored.Value;
        }
        RecoverInterruptedNotifications();
    }

    public string Register(string code, string serviceType, DateTimeOffset? pickupTime = null,
        bool queueInitialNotification = false)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        lock (_sync)
        {
            if (_entries.ContainsKey(code)) throw new InvalidOperationException("Duplicate booking code.");
            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [code] = new(code, hash, serviceType, _time.GetUtcNow(), null, PickupTime: pickupTime,
                    InitialNotificationQueued: queueInitialNotification)
            };
            Save(updated);
            _entries = updated;
        }
        return token;
    }

    public void Cancel(string code)
    {
        lock (_sync)
        {
            if (!_entries.ContainsKey(code)) return;
            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal);
            updated.Remove(code);
            Save(updated);
            _entries = updated;
        }
    }

    public BookingDispatchStatus? GetStatus(string? code, string? token)
    {
        if (string.IsNullOrWhiteSpace(code) || token is null || token.Length != 43) return null;
        var suppliedHash = SHA256.HashData(Encoding.ASCII.GetBytes(token));
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry)) return null;
            var expectedHash = Convert.FromHexString(entry.TokenHash);
            return CryptographicOperations.FixedTimeEquals(suppliedHash, expectedHash)
                ? ToDispatchStatus(entry) : null;
        }
    }

    public IReadOnlyDictionary<string, BookingDispatchStatus> GetDispatchesForAdmin(IEnumerable<string> codes)
    {
        lock (_sync)
            return codes.Distinct(StringComparer.Ordinal)
                .Where(code => _entries.ContainsKey(code))
                .ToDictionary(code => code, code => ToDispatchStatus(_entries[code]), StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, DriverAssignment> GetAssignmentsForAdmin(IEnumerable<string> codes)
    {
        lock (_sync)
            return codes.Distinct(StringComparer.Ordinal)
                .Where(code => _entries.TryGetValue(code, out var entry) && entry.Assignment is not null)
                .ToDictionary(code => code, code => _entries[code].Assignment!, StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, DriverAssignment> GetAllAssignmentsForAdmin()
    {
        lock (_sync)
            return _entries.Values.Where(entry => entry.Assignment is not null)
                .ToDictionary(entry => entry.Code, entry => entry.Assignment!, StringComparer.Ordinal);
    }

    public IReadOnlySet<string> GetAcceptedCodesForAdmin()
    {
        lock (_sync)
            return _entries.Values.Where(entry => entry.Assignment is not null)
                .Select(entry => entry.Code).ToHashSet(StringComparer.Ordinal);
    }

    public bool SetDriverMessages(string code, TelegramBookingMessage[] messages)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry)) return false;
            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [code] = entry with
                {
                    DriverMessages = (entry.DriverMessages ?? []).Concat(messages).Distinct().ToArray()
                }
            };
            Save(updated);
            _entries = updated;
            return entry.Assignment is not null || entry.CancelledAt is not null;
        }
    }

    public IReadOnlyList<TelegramBookingMessage> GetDriverMessages(string code)
    {
        lock (_sync)
            return _entries.TryGetValue(code, out var entry)
                ? entry.DriverMessages?.ToArray() ?? [] : [];
    }

    public bool PrepareDispatch(string code, bool prioritizeFourSeats)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry) || entry.Assignment is not null
                || entry.CancelledAt is not null || !IsDispatchOpen(entry, _time.GetUtcNow())) return false;
            var priority = entry.ServiceType == "4-seater" && prioritizeFourSeats;
            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [code] = entry with
                {
                    SevenSeatOpenAt = priority ? _time.GetUtcNow() + DriverDispatchRules.FourSeatPriority : null,
                    SevenSeatPending = priority,
                    NotifiedSevenSeatIds = [], AttemptedSevenSeatIds = []
                }
            };
            Save(updated);
            _entries = updated;
            return true;
        }
    }

    public void OpenSevenSeatsNow(string code)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry) || !entry.SevenSeatPending
                || entry.Assignment is not null) return;
            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [code] = entry with { SevenSeatOpenAt = _time.GetUtcNow() }
            };
            Save(updated);
            _entries = updated;
        }
    }

    public IReadOnlyList<PendingSevenSeatDispatch> GetDueSevenSeatDispatches()
    {
        var now = _time.GetUtcNow();
        lock (_sync)
            return _entries.Values.Where(entry => entry.ServiceType == "4-seater"
                    && entry.Assignment is null && entry.CancelledAt is null
                    && entry.SevenSeatPending && entry.SevenSeatOpenAt <= now
                    && IsDispatchOpen(entry, now))
                .Select(entry => new PendingSevenSeatDispatch(entry.Code, entry.SevenSeatOpenAt!.Value,
                    (entry.PreviousAssignments ?? []).Select(driver => driver.DriverId)
                        .Concat(entry.AttemptedSevenSeatIds ?? []).ToHashSet(),
                    (entry.NotifiedSevenSeatIds ?? []).ToHashSet())).ToArray();
    }

    public IReadOnlySet<Guid> BeginSevenSeatDelivery(PendingSevenSeatDispatch dispatch, IEnumerable<Guid> candidates)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(dispatch.Code, out var entry) || entry.SevenSeatOpenAt != dispatch.OpensAt
                || !entry.SevenSeatPending || entry.Assignment is not null || entry.CancelledAt is not null)
                return new HashSet<Guid>();
            var attempted = (entry.AttemptedSevenSeatIds ?? []).ToHashSet();
            var reserved = candidates.Where(id => !attempted.Contains(id)
                && !(entry.NotifiedSevenSeatIds ?? []).Contains(id)).ToHashSet();
            if (reserved.Count == 0) return reserved;
            attempted.UnionWith(reserved);
            // Persist before sending. An interrupted/ambiguous attempt must not send a duplicate on restart.
            Commit(dispatch.Code, entry with { AttemptedSevenSeatIds = attempted.ToArray() });
            return reserved;
        }
    }

    public void RecordSevenSeatDelivery(PendingSevenSeatDispatch dispatch, IEnumerable<Guid> sentDriverIds,
        bool completed, IEnumerable<Guid>? retryableDriverIds = null)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(dispatch.Code, out var entry) || entry.SevenSeatOpenAt != dispatch.OpensAt)
                return;
            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [dispatch.Code] = entry with
                {
                    AttemptedSevenSeatIds = (entry.AttemptedSevenSeatIds ?? []).Except(retryableDriverIds ?? []).ToArray(),
                    NotifiedSevenSeatIds = (entry.NotifiedSevenSeatIds ?? []).Concat(sentDriverIds).Distinct().ToArray(),
                    SevenSeatPending = !completed && entry.Assignment is null && entry.CancelledAt is null
                }
            };
            Save(updated);
            _entries = updated;
        }
    }

    public BookingClaimResult TryAccept(string code, DriverRecipient driver, Guid? referralId = null)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry)) return BookingClaimResult.NotFound;
            if (entry.CancelledAt is not null) return BookingClaimResult.Cancelled;
            if (entry.Assignment?.CompletedAt is not null) return BookingClaimResult.Completed;
            if (entry.Assignment is { } assignment)
                return assignment.DriverId == driver.Id ? BookingClaimResult.AlreadyYours : BookingClaimResult.AlreadyTaken;
            if (!IsDispatchOpen(entry, _time.GetUtcNow()))
                return BookingClaimResult.NotFound;
            if (entry.PreviousAssignments?.Any(previous => previous.DriverId == driver.Id) == true)
                return BookingClaimResult.NotEligible;
            if (driver.Active && !driver.Available) return BookingClaimResult.DriverBusy;
            if (!DriverDispatchRules.CanServe(entry.ServiceType, driver))
                return BookingClaimResult.NotEligible;
            if (IsBusy(driver.Id, _time.GetUtcNow())) return BookingClaimResult.DriverBusy;
            var referral = (entry.Referrals ?? []).Where(item => item.TargetDriverId == driver.Id
                    && item.StageStartedAt == (entry.LastReleaseAt ?? entry.CreatedAt))
                .OrderBy(item => item.RequestedAt).FirstOrDefault(item => referralId is { } id
                    ? item.Id == id : item.InvitedAt is not null);
            if (referralId is not null && referral is null) return BookingClaimResult.NotEligible;
            if (driver.SeatCount == 7 && entry.SevenSeatOpenAt > _time.GetUtcNow())
                return BookingClaimResult.FourSeatPriority;

            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [code] = entry with
                {
                    Assignment = new DriverAssignment(driver.Id, driver.Name, driver.VehicleType!,
                        driver.LicensePlate!, _time.GetUtcNow(), driver.PhoneNumber, SeatCount: driver.SeatCount,
                        ReferredByDriverId: referral?.SourceDriverId, ReferredByName: referral?.SourceName,
                        ReferralId: referral?.Id, ProgressTracked: true),
                    EscalatedAt = null,
                    SevenSeatPending = false,
                    Referrals = (entry.Referrals ?? []).Select(item => item.Id == referral?.Id
                        ? item with { AcceptedAt = _time.GetUtcNow() } : item).ToArray()
                }
            };
            Save(updated);
            _entries = updated;
            return BookingClaimResult.Accepted;
        }
    }

    public DispatchActionResult TryMarkContacted(string code, Guid driverId)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry)) return DispatchActionResult.NotFound;
            if (entry.Assignment is not { } assignment || assignment.DriverId != driverId)
                return DispatchActionResult.NotYours;
            if (assignment.CompletedAt is not null || assignment.PickedUpAt is not null)
                return DispatchActionResult.InvalidState;
            if (assignment.ContactedAt is not null) return DispatchActionResult.AlreadyDone;
            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [code] = entry with { Assignment = assignment with { ContactedAt = _time.GetUtcNow() } }
            };
            Save(updated);
            _entries = updated;
            return DispatchActionResult.Updated;
        }
    }

    public DispatchActionResult TryRelease(string code, Guid driverId, out DriverAssignment? released)
    {
        released = null;
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry)) return DispatchActionResult.NotFound;
            if (entry.Assignment is not { } assignment || assignment.DriverId != driverId)
                return DispatchActionResult.NotYours;
            if (assignment.PickedUpAt is not null || assignment.CompletedAt is not null)
                return DispatchActionResult.InvalidState;
            var now = _time.GetUtcNow();
            released = assignment with { ReleasedAt = now };
            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [code] = entry with
                {
                    Assignment = null,
                    PreviousAssignments = (entry.PreviousAssignments ?? []).Append(released).ToArray(),
                    LastReleaseAt = now,
                    EscalatedAt = null,
                    SevenSeatOpenAt = entry.ServiceType == "4-seater"
                        ? now + DriverDispatchRules.FourSeatPriority : null,
                    SevenSeatPending = false,
                    NotifiedSevenSeatIds = []
                }
            };
            Save(updated);
            _entries = updated;
            return DispatchActionResult.Updated;
        }
    }

    public IReadOnlyList<DispatchAlert> GetDueAlerts(DateTimeOffset now, TimeSpan after)
    {
        lock (_sync)
            return _entries.Values.Where(entry =>
                    IsDispatchOpen(entry, now)
                    && entry.CancelledAt is null && entry.EscalatedAt is null
                    && (entry.Assignment is null || entry.Assignment.ContactedAt is null
                        && entry.Assignment.PickedUpAt is null && entry.Assignment.CompletedAt is null))
                .Select(entry => new DispatchAlert(entry.Code,
                    entry.Assignment is null ? DispatchAlertKind.NoDriver : DispatchAlertKind.NoContact,
                    entry.Assignment?.AcceptedAt ?? entry.LastReleaseAt ?? entry.CreatedAt,
                    entry.Assignment?.Name))
                .Where(alert => alert.StageStartedAt <= now - after)
                .ToArray();
    }

    public bool TryMarkEscalated(DispatchAlert alert, DateTimeOffset now, TimeSpan after)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(alert.Code, out var entry) || entry.EscalatedAt is not null)
                return false;
            if (!IsDispatchOpen(entry, now) || entry.CancelledAt is not null || entry.Assignment?.PickedUpAt is not null
                || entry.Assignment?.CompletedAt is not null) return false;
            var kind = entry.Assignment is null ? DispatchAlertKind.NoDriver : DispatchAlertKind.NoContact;
            var startedAt = entry.Assignment?.AcceptedAt ?? entry.LastReleaseAt ?? entry.CreatedAt;
            if (kind != alert.Kind || startedAt != alert.StageStartedAt
                || entry.Assignment?.ContactedAt is not null || startedAt > now - after) return false;
            var updated = new Dictionary<string, Entry>(_entries, StringComparer.Ordinal)
            {
                [alert.Code] = entry with { EscalatedAt = now }
            };
            Save(updated);
            _entries = updated;
            return true;
        }
    }

    private static BookingDispatchStatus ToDispatchStatus(Entry entry) => new(
        entry.Assignment, entry.PreviousAssignments ?? [],
        entry.Assignment?.AcceptedAt ?? entry.LastReleaseAt ?? entry.CreatedAt,
        entry.EscalatedAt, entry.SevenSeatOpenAt, entry.CancelledAt, entry.Referrals ?? [], entry.PickupTime,
        SummarizeInitialNotification(entry));

    private static bool IsDispatchOpen(Entry entry, DateTimeOffset now) =>
        BookingWorkflowRules.IsDispatchOpen(entry.LastReleaseAt ?? entry.CreatedAt, entry.PickupTime, now);

    private static string RecordName(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))) + ".enc";

    private void Save(Dictionary<string, Entry> entries)
    {
        // Each domain transition changes one entry. Persist before publishing it in memory.
        var changes = entries.Where(item => !_entries.TryGetValue(item.Key, out var old)
            || !ReferenceEquals(old, item.Value))
            .Select(item => new StoredEntry(item.Key, item.Value))
            .Concat(_entries.Keys.Where(code => !entries.ContainsKey(code)).Select(code => new StoredEntry(code, null)))
            .ToArray();
        if (changes.Length > 1) throw new InvalidOperationException("A status transition must affect one booking.");
        foreach (var change in changes)
            EncryptedFile.Write(Path.Combine(_recordsDirectory, RecordName(change.Code)), change, _key);
    }
}
