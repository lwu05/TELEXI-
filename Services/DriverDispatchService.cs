using System.Security.Cryptography;

namespace Telexi.Services;

public sealed class DriverDispatchService : BackgroundService
{
    private readonly EncryptedBookingStatusStore _statuses;
    private readonly TelegramNotifier _telegram;
    private readonly ILogger<DriverDispatchService> _logger;

    public DriverDispatchService(EncryptedBookingStatusStore statuses, TelegramNotifier telegram,
        ILogger<DriverDispatchService> logger)
    {
        _statuses = statuses;
        _telegram = telegram;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                foreach (var pending in _statuses.GetDueSevenSeatDispatches())
                {
                    try { await _telegram.SendSevenSeatFallbackAsync(pending, stoppingToken); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                        or CryptographicException or InvalidDataException)
                    {
                        _logger.LogWarning("Seven-seat dispatch failed for booking {BookingCode}", pending.Code);
                    }
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
