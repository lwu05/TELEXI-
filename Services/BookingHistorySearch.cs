using System.Globalization;
using System.Text;
using Telexi.Models;

namespace Telexi.Services;

public sealed class BookingHistorySearch(string query)
{
    private static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");
    private readonly string _term = Fold(query.Trim());

    public bool Matches(Booking booking, DriverAssignment? driver, string? driverPhone, BookingDispatchStatus? dispatch = null)
    {
        bool Contains(string? value) => value is not null && Fold(value).Contains(_term, StringComparison.Ordinal);

        return Contains(booking.Code)
            || Contains(booking.CustomerName)
            || Contains(booking.PhoneNumber)
            || Contains(booking.PickupLocation)
            || Contains(booking.DropoffLocation)
            || Contains(booking.ServiceType)
            || Contains(booking.ServiceType == "7-seater" ? "xe 7 chỗ" : "xe 4 chỗ")
            || Contains(booking.IsRoundTrip ? "khứ hồi" : "một chiều")
            || Contains(driver is null ? "chờ nhận" : "đã nhận")
            || Contains(booking.CreatedAt.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm", Vietnamese))
            || Contains(booking.ReturnTime?.ToOffset(TimeSpan.FromHours(7)).ToString("dd/MM/yyyy HH:mm", Vietnamese))
            || Contains(booking.TotalDistanceKm?.ToString("0.##", Vietnamese))
            || Contains(driver?.Name)
            || Contains(driver?.VehicleType)
            || Contains(driver?.LicensePlate)
            || Contains(driverPhone)
            || Contains(driver?.ReferredByName)
            || Contains(dispatch?.CancelledAt is not null ? "đã hủy" : null)
            || Contains(driver?.CompletedAt is not null ? "hoàn tất" : driver?.PickedUpAt is not null ? "đang chở khách" : null)
            || (dispatch?.Referrals ?? []).Any(item => Contains(item.SourceName) || Contains(item.TargetName))
            || (dispatch?.PreviousAssignments ?? []).Any(item => Contains(item.Name)
                || Contains(item.PhoneNumber) || Contains(item.LicensePlate) || Contains(item.VehicleType));
    }

    private static string Fold(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark) continue;
            result.Append(character is 'đ' or 'Đ' ? 'd' : char.ToLowerInvariant(character));
        }
        return result.ToString();
    }
}
