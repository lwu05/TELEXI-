using System.Security.Cryptography;

namespace Telexi.Services;

public sealed class DispatchReminderService : BackgroundService
{
    private static readonly TimeSpan AlertAfter = TimeSpan.FromMinutes(5);
    private readonly EncryptedBookingStatusStore _statuses;
    private readonly EncryptedBookingStore _bookings;
    private readonly TelegramNotifier _telegram;
    private readonly ILogger<DispatchReminderService> _logger;

    public DispatchReminderService(EncryptedBookingStatusStore statuses, EncryptedBookingStore bookings,
        TelegramNotifier telegram, ILogger<DispatchReminderService> logger)
    {
        _statuses = statuses;
        _bookings = bookings;
        _telegram = telegram;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            do
            {
                foreach (var alert in _statuses.GetDueAlerts(DateTimeOffset.UtcNow, AlertAfter))
                {
                    try
                    {
                        var booking = await _bookings.FindByCodeAsync(alert.Code, stoppingToken);
                        if (await _telegram.SendDispatchAlertAsync(alert, booking, stoppingToken))
                            _statuses.TryMarkEscalated(alert, DateTimeOffset.UtcNow, AlertAfter);
                        else _logger.LogWarning("Dispatch alert delivery failed for booking {BookingCode}", alert.Code);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                        or CryptographicException or InvalidDataException)
                    {
                        _logger.LogWarning("Dispatch alert could not be prepared for booking {BookingCode}", alert.Code);
                    }
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
