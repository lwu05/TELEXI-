using System.ComponentModel.DataAnnotations;

namespace Telexi.Models;

public sealed class BookingStatusRequest
{
    [Required, StringLength(22, MinimumLength = 16)]
    public string Code { get; set; } = string.Empty;

    [Required, StringLength(43, MinimumLength = 43)]
    public string Token { get; set; } = string.Empty;
}
