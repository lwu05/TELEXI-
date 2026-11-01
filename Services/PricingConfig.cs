namespace Telexi.Services;

public sealed class PricingConfig
{
    public string Notice { get; set; } = string.Empty;
    public decimal? EstimateMarginPercent { get; set; }
    public Dictionary<string, VehicleFare> Vehicles { get; set; } = new();
    public List<FixedRouteFare> FixedRoutes { get; set; } = [];
}

public sealed class VehicleFare
{
    public string Label { get; set; } = string.Empty;
    public decimal? OpeningKm { get; set; }
    public decimal? OpeningFare { get; set; }
    public decimal? MinimumFare { get; set; }
    public List<DistanceTier> Tiers { get; set; } = [];
    public string? NightStart { get; set; }
    public string? NightEnd { get; set; }
    public decimal? NightFee { get; set; }
    public decimal? RoundTripPercent { get; set; }
    public decimal? AirportFee { get; set; }
    public decimal? StationFee { get; set; }
}

public sealed class DistanceTier
{
    // UpToKm là tổng quãng đường tính từ điểm đón; null nghĩa là bậc cuối.
    public decimal? UpToKm { get; set; }
    public decimal? RatePerKm { get; set; }
}

public sealed class FixedRouteFare
{
    public string Label { get; set; } = string.Empty;
    public string FromContains { get; set; } = string.Empty;
    public string ToContains { get; set; } = string.Empty;
    public string ServiceType { get; set; } = string.Empty;
    public decimal? Fare { get; set; }
}
