using Telexi.Models;
using System.Collections.Concurrent;

namespace Telexi.Services;

public sealed partial class TelegramNotifier
{
    private readonly ConcurrentDictionary<string, byte> _initialSending = new(StringComparer.Ordinal);

    public async Task<bool> SendQueuedBookingAsync(Booking booking, CancellationToken cancellationToken)
    {
        if (!_initialSending.TryAdd(booking.Code, 0)) return false;
        try
        {
            // A previous attempt may have ended with a temporary disk error after its HTTP call.
            _statuses.RecoverInterruptedNotifications(booking.Code);
            return await DeliverInitialBookingAsync(booking, cancellationToken);
        }
        finally { _initialSending.TryRemove(booking.Code, out _); }
    }

    private async Task<bool> DeliverInitialBookingAsync(Booking booking, CancellationToken cancellationToken)
    {
        if (!IsConfigured) return false;
        if (_statuses.IsInitialNotificationFinished(booking.Code)) return true;
        var busy = _statuses.GetBusyDriverIds();
        var plan = DriverDispatchRules.Plan(booking.ServiceType, _drivers.GetActive(), busy);
        var recipients = plan.Immediate.Select(driver => new InitialNotificationRecipient(driver.ChatId,
            driver.Id, driver.ChatId == _chatId)).ToList();
        if (!recipients.Any(item => item.IsOperator)) recipients.Add(new(_chatId!, null, true));
        var job = _statuses.PrepareInitialNotification(booking.Code, recipients.ToArray(), plan.PrioritizeFourSeats);
        if (job is null) return true;

        await Parallel.ForEachAsync(job.Recipients, new ParallelOptions
        {
            MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken
        }, async (target, ct) =>
        {
            var attempt = _statuses.BeginInitialNotification(booking.Code, target.ChatId);
            if (attempt is null) return;
            // Recheck registry/availability: permission may have changed while this request was queued.
            var current = _drivers.GetActive().FirstOrDefault(driver => driver.Id == attempt.DriverId
                && driver.ChatId == attempt.ChatId && DriverDispatchRules.CanServe(booking.ServiceType, driver)
                && !_statuses.GetBusyDriverIds().Contains(driver.Id));
            var isOperator = attempt.IsOperator && attempt.ChatId == _chatId;
            if (current is null && !isOperator)
            {
                _statuses.FinishInitialNotification(booking.Code, attempt, false, false, null, skipped: true);
                return;
            }
            var result = await SendBookableAsync(attempt.ChatId, FormatBooking(booking)
                + "\nChỉ đến điểm đón sau khi bot xác nhận bạn đã nhận cuốc.", booking.Code, ct,
                canAccept: current is not null, allowReferral: booking.ServiceType == "7-seater");
            var message = result.Sent && result.MessageId is { } id
                ? new TelegramBookingMessage(attempt.ChatId, id, HasAcceptButton: current is not null) : null;
            var closed = _statuses.FinishInitialNotification(booking.Code, attempt,
                result.Sent, result.Retryable, message);
            if (closed && message is not null) await RemoveBookingButtonsAsync(booking.Code, [message], ct);
            if (!result.Sent)
                _logger.LogWarning("Initial Telegram delivery needs retry/review for booking {BookingCode}", booking.Code);
        });

        var finished = _statuses.IsInitialNotificationFinished(booking.Code);
        // Preserve the existing early fallback when no four-seat delivery was confirmed.
        if (finished && !_statuses.GetDriverMessages(booking.Code).Any(item => item.HasAcceptButton))
            _statuses.OpenSevenSeatsNow(booking.Code);
        return finished;
    }
}
