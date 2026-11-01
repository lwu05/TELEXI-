using System.Globalization;

namespace Telexi.Services;

public sealed record QuoteInput(
    string ServiceType,
    decimal? DistanceKm,
    DateTimeOffset PickupTime,
    bool IsRoundTrip = false,
    bool IsAirport = false,
    bool IsStation = false,
    string PickupLocation = "",
    string DropoffLocation = "");

public sealed record PriceQuote(decimal Low, decimal High, bool IsFixedRoute);

public static class PricingCalculator
{
    public static PriceQuote? Calculate(PricingConfig config, QuoteInput input)
    {
        if (input.DistanceKm is null or < 0
            || !config.Vehicles.TryGetValue(input.ServiceType, out var vehicle)
            || config.EstimateMarginPercent is null or < 0 or > 100)
            return null;

        var fixedRoute = config.FixedRoutes.FirstOrDefault(route =>
            route.ServiceType == input.ServiceType
            && !string.IsNullOrWhiteSpace(route.FromContains)
            && !string.IsNullOrWhiteSpace(route.ToContains)
            && input.PickupLocation.Contains(route.FromContains, StringComparison.OrdinalIgnoreCase)
            && input.DropoffLocation.Contains(route.ToContains, StringComparison.OrdinalIgnoreCase));

        var baseFare = fixedRoute?.Fare ?? DistanceFare(vehicle, input.DistanceKm.Value);
        if (baseFare is null or < 0) return null;
        var total = baseFare.Value;

        if (IsNight(vehicle, input.PickupTime))
        {
            if (vehicle.NightFee is null or < 0) return null;
            total += vehicle.NightFee.Value;
        }

        if (input.IsRoundTrip)
        {
            if (vehicle.RoundTripPercent is null or < 0) return null;
            total += baseFare.Value * vehicle.RoundTripPercent.Value / 100m;
        }

        if (input.IsAirport)
        {
            if (vehicle.AirportFee is null or < 0) return null;
            total += vehicle.AirportFee.Value;
        }

        if (input.IsStation)
        {
            if (vehicle.StationFee is null or < 0) return null;
            total += vehicle.StationFee.Value;
        }

        var margin = config.EstimateMarginPercent.Value / 100m;
        return new PriceQuote(
            RoundUpThousand(total * (1m - margin)),
            RoundUpThousand(total * (1m + margin)),
            fixedRoute is not null);
    }

    private static decimal? DistanceFare(VehicleFare vehicle, decimal km)
    {
        if (vehicle.OpeningKm is null or < 0 || vehicle.OpeningFare is null or < 0
            || vehicle.MinimumFare is null or < 0 || vehicle.Tiers.Count == 0)
            return null;

        var total = vehicle.OpeningFare.Value;
        var cursor = vehicle.OpeningKm.Value;
        if (km <= cursor) return Math.Max(total, vehicle.MinimumFare.Value);

        foreach (var tier in vehicle.Tiers)
        {
            if (tier.RatePerKm is null or < 0 || tier.UpToKm is < 0) return null;
            var end = Math.Min(km, tier.UpToKm ?? km);
            if (end <= cursor) return null;
            total += (end - cursor) * tier.RatePerKm.Value;
            cursor = end;
            if (cursor >= km) return Math.Max(total, vehicle.MinimumFare.Value);
        }

        return null; // Thiếu bậc giá cuối cho quãng đường này.
    }

    private static bool IsNight(VehicleFare vehicle, DateTimeOffset pickupTime)
    {
        if (!TimeOnly.TryParseExact(vehicle.NightStart, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !TimeOnly.TryParseExact(vehicle.NightEnd, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            return false;

        var localTime = TimeOnly.FromDateTime(pickupTime.ToOffset(TimeSpan.FromHours(7)).DateTime);
        return start <= end ? localTime >= start && localTime < end : localTime >= start || localTime < end;
    }

    private static decimal RoundUpThousand(decimal amount) => Math.Ceiling(Math.Max(0m, amount) / 1000m) * 1000m;
}
