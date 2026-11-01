using Telexi.Services;

// Giá ở đây chỉ là dữ liệu giả lập để kiểm tra hàm tính, không đưa lên giao diện.
var config = new PricingConfig
{
    EstimateMarginPercent = 0,
    Vehicles = new Dictionary<string, VehicleFare>
    {
        ["4-seater"] = new()
        {
            Label = "Test vehicle",
            OpeningKm = 2,
            OpeningFare = 20_000,
            MinimumFare = 30_000,
            Tiers = [new() { UpToKm = 10, RatePerKm = 10_000 }, new() { RatePerKm = 8_000 }],
            NightStart = "22:00",
            NightEnd = "05:00",
            NightFee = 10_000,
            RoundTripPercent = 80,
            AirportFee = 5_000,
            StationFee = 3_000
        }
    },
    FixedRoutes = [new() { Label = "Test route", FromContains = "A", ToContains = "B", ServiceType = "4-seater", Fare = 70_000 }]
};

var day = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.FromHours(7));
var night = new DateTimeOffset(2026, 10, 26, 23, 0, 0, TimeSpan.FromHours(7));
var checks = new (string Name, QuoteInput Input, decimal? Expected)[]
{
    ("under opening km", new("4-seater", 1, day), 30_000),
    ("exact tier boundary", new("4-seater", 10, day), 100_000),
    ("long journey", new("4-seater", 12, day), 116_000),
    ("night", new("4-seater", 10, night), 110_000),
    ("round trip", new("4-seater", 10, day, IsRoundTrip: true), 180_000),
    ("fixed route", new("4-seater", 10, day, PickupLocation: "Point A", DropoffLocation: "Point B"), 70_000),
    ("station", new("4-seater", 10, day, IsStation: true), 103_000),
    ("missing distance", new("4-seater", null, day), null)
};

foreach (var check in checks)
{
    var actual = PricingCalculator.Calculate(config, check.Input)?.Low;
    if (actual != check.Expected)
        throw new Exception($"{check.Name}: expected {check.Expected}, got {actual}");
    Console.WriteLine($"PASS {check.Name}");
}
