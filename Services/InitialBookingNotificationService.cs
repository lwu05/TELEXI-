using System.Security.Cryptography;

namespace Telexi.Services;

public sealed class InitialBookingNotificationService(EncryptedBookingStore bookings, TelegramNotifier telegram,
    ILogger<InitialBookingNotificationService> logger) : BackgroundService
{
    public async Task ProcessPendingAsync(CancellationToken cancellationToken)
    {
        if (!telegram.IsConfigured) return;
        await Parallel.ForEachAsync(bookings.GetDueInitialNotifications(), new ParallelOptions
        {
            MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken
        }, async (code, ct) =>
        {
            var version = bookings.InitialNotificationVersion(code);
            try
            {
                var booking = await bookings.FindByCodeAsync(code, ct);
                if (booking is null || !booking.QueueInitialNotification
                    || await telegram.SendQueuedBookingAsync(booking, ct))
                    bookings.CompleteInitialNotification(code, version);
                else bookings.ScheduleInitialNotification(code, TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                logger.LogWarning("Could not process initial notification for booking {BookingCode}", code);
                bookings.ScheduleInitialNotification(code, TimeSpan.FromSeconds(30));
            }
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do { await ProcessPendingAsync(stoppingToken); }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
