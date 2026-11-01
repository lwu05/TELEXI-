namespace Telexi.Services;

public sealed record DriverDispatchPlan(IReadOnlyList<DriverRecipient> Immediate,
    IReadOnlyList<DriverRecipient> Deferred, bool PrioritizeFourSeats);

public static class DriverDispatchRules
{
    public static readonly TimeSpan FourSeatPriority = TimeSpan.FromSeconds(30);

    public static bool CanServe(string serviceType, DriverRecipient driver) =>
        driver.Active && driver.Available && driver.SeatCount is 4 or 7
        && (serviceType == "4-seater" || serviceType == "7-seater" && driver.SeatCount == 7)
        && long.TryParse(driver.ChatId, out var chatId) && chatId > 0
        && !string.IsNullOrWhiteSpace(driver.VehicleType)
        && !string.IsNullOrWhiteSpace(driver.LicensePlate);

    public static DriverDispatchPlan Plan(string serviceType, IEnumerable<DriverRecipient> drivers,
        IReadOnlySet<Guid> excluded)
    {
        var eligible = drivers.Where(driver => !excluded.Contains(driver.Id) && CanServe(serviceType, driver)).ToArray();
        var preferred = eligible.Where(driver => driver.SeatCount == 4).ToArray();
        return serviceType == "4-seater" && preferred.Length > 0
            ? new(preferred, eligible.Where(driver => driver.SeatCount == 7).ToArray(), true)
            : new(eligible, [], false);
    }
}
