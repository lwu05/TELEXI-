namespace Telexi.Services;

public enum NotificationDeliveryState { Pending, Sending, Sent, NeedsReview, Skipped }
public sealed record InitialNotificationRecipient(string ChatId, Guid? DriverId, bool IsOperator,
    NotificationDeliveryState State = NotificationDeliveryState.Pending, int Attempts = 0,
    DateTimeOffset? NextAttemptAt = null, int? MessageId = null);
public sealed record InitialNotificationJob(InitialNotificationRecipient[] Recipients);
public sealed record InitialNotificationSummary(int Sent, int Pending, int NeedsReview, int DriversSent = 0);

public sealed partial class EncryptedBookingStatusStore
{
    public void ReconcileInitialNotifications(EncryptedBookingStore bookings)
    {
        // Run only at startup, after the committed booking index has been restored.
        lock (_sync)
        {
            foreach (var code in bookings.GetDueInitialNotifications(int.MaxValue))
                if (!_entries.ContainsKey(code))
                    throw new InvalidDataException("Committed booking status is missing. Restore a consistent backup.");
            foreach (var code in _entries.Values.Where(entry => entry.InitialNotificationQueued
                         && !bookings.ContainsCommittedCode(entry.Code)).Select(entry => entry.Code).ToArray())
                Cancel(code);
        }
    }

    internal void RecoverInterruptedNotifications(string? code = null)
    {
        lock (_sync)
        {
            foreach (var entry in _entries.Values.Where(entry => (code is null || entry.Code == code)
                         && entry.InitialNotification?.Recipients.Any(item => item.State == NotificationDeliveryState.Sending) == true).ToArray())
            {
                // Telegram has no sendMessage idempotency key. Do not replay an unknown delivery.
                Commit(entry.Code, entry with { InitialNotification = new(entry.InitialNotification!.Recipients
                    .Select(item => item.State == NotificationDeliveryState.Sending
                        ? item with { State = NotificationDeliveryState.NeedsReview } : item).ToArray()) });
            }
        }
    }

    private bool CanSendInitial(Entry entry) => entry.Assignment is null && entry.CancelledAt is null
        && entry.LastReleaseAt is null && IsDispatchOpen(entry, _time.GetUtcNow());

    public InitialNotificationJob? PrepareInitialNotification(string code,
        InitialNotificationRecipient[] recipients, bool prioritizeFourSeats)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry) || !CanSendInitial(entry)) return null;
            if (entry.InitialNotification is { } existing) return existing;
            if (recipients.Length > 21 || recipients.Select(item => item.ChatId).Distinct().Count() != recipients.Length)
                throw new ArgumentException("Invalid notification recipients.");
            var priority = entry.ServiceType == "4-seater" && prioritizeFourSeats;
            var job = new InitialNotificationJob(recipients);
            Commit(code, entry with
            {
                InitialNotificationQueued = true, InitialNotification = job,
                SevenSeatOpenAt = priority ? _time.GetUtcNow() + DriverDispatchRules.FourSeatPriority : null,
                SevenSeatPending = priority, NotifiedSevenSeatIds = [], AttemptedSevenSeatIds = []
            });
            return job;
        }
    }

    public InitialNotificationRecipient? BeginInitialNotification(string code, string chatId)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry) || !CanSendInitial(entry)
                || entry.InitialNotification is not { } job) return null;
            var item = job.Recipients.SingleOrDefault(item => item.ChatId == chatId);
            if (item is null || item.State != NotificationDeliveryState.Pending
                || item.NextAttemptAt > _time.GetUtcNow()) return null;
            var attempt = item with { State = NotificationDeliveryState.Sending, Attempts = item.Attempts + 1 };
            Commit(code, entry with { InitialNotification = new(job.Recipients
                .Select(item => item.ChatId == chatId ? attempt : item).ToArray()) });
            return attempt;
        }
    }

    // The result and Telegram message reference are committed together before removing old buttons.
    public bool FinishInitialNotification(string code, InitialNotificationRecipient attempt,
        bool sent, bool retryable, TelegramBookingMessage? message, bool skipped = false)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry) || entry.InitialNotification is not { } job) return true;
            var item = job.Recipients.SingleOrDefault(item => item.ChatId == attempt.ChatId);
            if (item is null || item.Attempts != attempt.Attempts || item.State != NotificationDeliveryState.Sending)
                return !CanSendInitial(entry);
            var state = skipped ? NotificationDeliveryState.Skipped : sent ? NotificationDeliveryState.Sent
                : retryable && item.Attempts < 5 ? NotificationDeliveryState.Pending : NotificationDeliveryState.NeedsReview;
            var result = item with { State = state, MessageId = message?.MessageId,
                NextAttemptAt = state == NotificationDeliveryState.Pending
                    ? _time.GetUtcNow().AddSeconds(5 * Math.Pow(2, item.Attempts - 1)) : null };
            Commit(code, entry with
            {
                InitialNotification = new(job.Recipients.Select(item => item.ChatId == result.ChatId ? result : item).ToArray()),
                DriverMessages = message is null ? entry.DriverMessages
                    : (entry.DriverMessages ?? []).Append(message).Distinct().ToArray()
            });
            return !CanSendInitial(entry);
        }
    }

    public bool IsInitialNotificationFinished(string code)
    {
        lock (_sync)
            return !_entries.TryGetValue(code, out var entry) || !CanSendInitial(entry)
                || entry.InitialNotification is { } job && job.Recipients.All(item =>
                    item.State is not (NotificationDeliveryState.Pending or NotificationDeliveryState.Sending));
    }

    public bool RetryInitialNotification(string code)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(code, out var entry) || !CanSendInitial(entry)
                || entry.InitialNotification is not { } job
                || !job.Recipients.Any(item => item.State == NotificationDeliveryState.NeedsReview)) return false;
            Commit(code, entry with
            {
                InitialNotification = new(job.Recipients.Select(item => item.State == NotificationDeliveryState.NeedsReview
                    ? item with { State = NotificationDeliveryState.Pending, NextAttemptAt = null } : item).ToArray()),
                SevenSeatPending = entry.SevenSeatOpenAt is not null
            });
            return true;
        }
    }

    public IReadOnlyDictionary<string, NotificationDeliveryState> GetInitialRecipientStates(string code)
    {
        lock (_sync)
            return _entries.TryGetValue(code, out var entry) && entry.InitialNotification is { } job
                ? job.Recipients.ToDictionary(item => item.ChatId, item => item.State, StringComparer.Ordinal)
                : new Dictionary<string, NotificationDeliveryState>();
    }

    private static InitialNotificationSummary? SummarizeInitialNotification(Entry entry)
    {
        if (!entry.InitialNotificationQueued) return null;
        var items = entry.InitialNotification?.Recipients;
        return items is null ? new(0, 1, 0) : new(
            items.Count(item => item.State == NotificationDeliveryState.Sent),
            items.Count(item => item.State is NotificationDeliveryState.Pending or NotificationDeliveryState.Sending),
            items.Count(item => item.State == NotificationDeliveryState.NeedsReview),
            items.Count(item => item.State == NotificationDeliveryState.Sent
                && (entry.DriverMessages ?? []).Any(message => message.ChatId == item.ChatId
                    && message.MessageId == item.MessageId && message.HasAcceptButton)));
    }
}
