using System.ComponentModel.DataAnnotations;
using Telexi.Services;

namespace Telexi.Models;

public sealed class AdminLoginRequest
{
    [Required, StringLength(256)]
    public string Password { get; set; } = string.Empty;
}

public class DriverDetailsInput
{
    [Required, StringLength(80, MinimumLength = 2)]
    public string Name { get; set; } = string.Empty;

    [Required, StringLength(24)]
    public string PhoneNumber { get; set; } = string.Empty;

    [AllowedValues(4, 7)]
    public int SeatCount { get; set; }

    [Required, StringLength(50, MinimumLength = 2)]
    public string VehicleType { get; set; } = string.Empty;

    [Required, RegularExpression(@"^[0-9A-Za-z][0-9A-Za-z .-]{3,18}[0-9A-Za-z]$")]
    public string LicensePlate { get; set; } = string.Empty;
}

public sealed class DriverInput : DriverDetailsInput
{
    [Required, RegularExpression(@"^[1-9][0-9]{4,18}$")]
    public string ChatId { get; set; } = string.Empty;
}

public sealed record AdminDashboardModel(IReadOnlyList<DriverRecipient> Drivers, string? Notice,
    IReadOnlyList<TelegramNotifier.TelegramChatCandidate>? RecentChats = null,
    IReadOnlySet<Guid>? BusyDriverIds = null);

public sealed record AdminBookingRow(Booking Booking, DriverAssignment? Driver, string? DriverPhone,
    BookingDispatchStatus? Dispatch);
public sealed record AdminBookingHistoryModel(IReadOnlyList<AdminBookingRow> Orders, int Page,
    bool HasMore, BookingHistorySummary Summary, int MatchingCount, string Search, string Sort,
    string? Error = null, string Filter = "all", IReadOnlyList<DriverActivityStat>? DriverStatistics = null,
    int AttentionCount = 0, int CompletedCount = 0, int CancelledCount = 0, int OnTripCount = 0);
