namespace Telexi.Models;

public sealed class MapSearchRequest
{
    public string Text { get; set; } = string.Empty;
    public double? FocusLat { get; set; }
    public double? FocusLng { get; set; }
}

public sealed class MapPlaceRequest
{
    public string RefId { get; set; } = string.Empty;
}

public sealed class MapPointRequest
{
    public double Lat { get; set; }
    public double Lng { get; set; }
    public string? Proof { get; set; }
}

public sealed class MapRouteRequest
{
    public MapPointRequest? Pickup { get; set; }
    public MapPointRequest? Dropoff { get; set; }
    public string ServiceType { get; set; } = "4-seater";
    public DateTimeOffset? PickupTime { get; set; }
    public bool IsRoundTrip { get; set; }
    public bool IsAirport { get; set; }
    public bool IsStation { get; set; }
    public string PickupLocation { get; set; } = string.Empty;
    public string DropoffLocation { get; set; } = string.Empty;
}
