namespace Telexi.Services;

public static class BookingTimeRules
{
    public static string? Validate(DateTimeOffset? pickup, DateTimeOffset? back, bool roundTrip,
        DateTimeOffset now, int? outwardMinutes = null)
    {
        if (pickup is { } at && (at < now.AddMinutes(5) || at > now.AddDays(30)))
            return "Giờ đón cần sau ít nhất 5 phút và trong vòng 30 ngày tới.";
        if (back is not { } returnAt) return null;
        if (!roundTrip) return "Chỉ chọn giờ về khi đặt chuyến khứ hồi.";
        if (returnAt > now.AddDays(30)) return "Giờ về cần nằm trong vòng 30 ngày tới.";
        var minimum = (pickup ?? now).AddMinutes(Math.Max(30, outwardMinutes ?? 0));
        if (returnAt < minimum)
            return outwardMinutes > 30
                ? "Giờ về sớm hơn thời gian dự kiến đến nơi. Vui lòng chọn giờ về muộn hơn hoặc để tài xế xác nhận."
                : "Giờ về cần sau giờ đón ít nhất 30 phút.";
        return null;
    }
}
