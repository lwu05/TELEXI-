using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Telexi.Services;

internal static class ScheduledBookingTests
{
    public static void Run(string root, string key, IWebHostEnvironment environment)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:DataKey"] = key, ["Security:DataDirectory"] = Path.Combine(root, "scheduled")
        }).Build();
        var clock = new DispatchTestClock(DateTimeOffset.UtcNow);
        var pickup = clock.GetUtcNow().AddDays(7);
        var now = clock.GetUtcNow();
        Check(BookingTimeRules.Validate(now.AddMinutes(4), null, false, now) is not null
            && BookingTimeRules.Validate(now.AddMinutes(5), null, false, now) is null
            && BookingTimeRules.Validate(now.AddDays(30).AddSeconds(1), null, false, now) is not null,
            "Server enforces the five-minute and thirty-day pickup boundaries");
        Check(BookingTimeRules.Validate(pickup, pickup.AddHours(1), true, now, 180) is not null
            && BookingTimeRules.Validate(pickup, pickup.AddHours(3), true, now, 180) is null
            && BookingTimeRules.Validate(pickup, null, true, now, 180) is null
            && BookingTimeRules.Validate(pickup, pickup.AddHours(3), false, now) is not null,
            "Server validates return time against its own route duration while allowing an unspecified return");
        var store = new EncryptedBookingStatusStore(settings, environment, clock);
        store.Register("TX261029AAAA0001", "7-seater", pickup);
        store.Register("TX261029AAAA0002", "4-seater", pickup);
        store.Register("TX261029AAAA0003", "7-seater");
        store.PrepareDispatch("TX261029AAAA0002", true);
        var seven = new DriverRecipient(Guid.NewGuid(), "Xe bảy", "12345", true,
            "0901234567", 7, "SUV", "76A-12345");
        var source = seven with { Id = Guid.NewGuid(), SeatCount = 4, ChatId = "12346" };
        clock.Advance(TimeSpan.FromDays(2));
        store = new EncryptedBookingStatusStore(settings, environment, clock);
        Check(store.IsOpenSevenSeat("TX261029AAAA0001")
            && store.GetOpenSevenSeatCodes().Contains("TX261029AAAA0001")
            && !store.IsOpenSevenSeat("TX261029AAAA0003"), "Future scheduled trips remain open after restart; old immediate requests expire");
        Check(store.GetDueSevenSeatDispatches().Any(item => item.Code == "TX261029AAAA0002"),
            "Delayed dispatch survives downtime for a future scheduled pickup");
        Check(store.TryCreateReferral("TX261029AAAA0001", source, seven).Result == DispatchActionResult.Updated,
            "Drivers can refer a registered seven-seat driver for a future booking older than 24 hours");
        var status = store.GetAllDispatchesForAdmin()["TX261029AAAA0001"];
        Check(BookingWorkflowRules.NeedsAttention(status, clock.GetUtcNow())
            && store.GetDueAlerts(clock.GetUtcNow(), TimeSpan.FromMinutes(5)).Any(item => item.Code == "TX261029AAAA0001"),
            "Admin attention and operator alerts include future bookings awaiting a driver");
        Check(store.TryAccept("TX261029AAAA0001", seven) == BookingClaimResult.Accepted,
            "A driver can accept an advance booking more than 24 hours after creation");
        clock.Advance(TimeSpan.FromDays(7));
        Check(store.TryAccept("TX261029AAAA0002", seven) == BookingClaimResult.NotFound,
            "Unassigned scheduled trips expire after the pickup grace period");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}
