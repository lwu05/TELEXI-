using System.Text.Json.Serialization;

namespace Telexi.Models;

// Stored only inside the encrypted booking record; never returned by public endpoints.
public sealed record BookingSubmissionReceipt(Guid RequestId, string Fingerprint, string StatusToken,
    DateTimeOffset ExpiresAt);

public sealed record Booking(
    string Code,
    string CustomerName,
    string PhoneNumber,
    string PickupLocation,
    string DropoffLocation,
    string ServiceType,
    DateTimeOffset? PickupTime,
    DateTimeOffset CreatedAt,
    decimal? DistanceKm,
    int? DurationMinutes,
    decimal? EstimatedLow,
    decimal? EstimatedHigh,
    bool IsRoundTrip,
    bool IsAirport,
    bool IsStation,
    MapPointRequest? PickupPoint,
    MapPointRequest? DropoffPoint,
    DateTimeOffset? ReturnTime = null,
    decimal? ReturnDistanceKm = null,
    int? ReturnDurationMinutes = null,
    BookingSubmissionReceipt? Submission = null,
    bool QueueInitialNotification = false)
{
    [JsonIgnore]
    public decimal? TotalDistanceKm => DistanceKm is { } outward
        ? IsRoundTrip ? ReturnDistanceKm is { } back ? outward + back : null : outward
        : null;
}
