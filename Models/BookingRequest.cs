using System.ComponentModel.DataAnnotations;

namespace Telexi.Models;

public sealed class BookingRequest
{
    [Required, StringLength(100, MinimumLength = 2)]
    public string CustomerName { get; set; } = string.Empty;

    [Required, StringLength(20)]
    public string PhoneNumber { get; set; } = string.Empty;

    [Required, StringLength(200, MinimumLength = 3)]
    public string PickupLocation { get; set; } = string.Empty;

    [Required, StringLength(200, MinimumLength = 3)]
    public string DropoffLocation { get; set; } = string.Empty;

    [Required]
    public string ServiceType { get; set; } = string.Empty;

    public DateTimeOffset? PickupTime { get; set; }
    public DateTimeOffset? ReturnTime { get; set; }

    public MapPointRequest? PickupPoint { get; set; }
    public MapPointRequest? DropoffPoint { get; set; }
    public bool IsRoundTrip { get; set; }
    public bool IsAirport { get; set; }
    public bool IsStation { get; set; }

    public Guid RequestId { get; set; }

    [StringLength(100)]
    public string? Website { get; set; }
}
