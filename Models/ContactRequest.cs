using System.ComponentModel.DataAnnotations;

namespace Telexi.Models;

public sealed class ContactRequest
{
    [Required, StringLength(20)]
    public string Phone { get; set; } = string.Empty;

    [StringLength(1000)]
    public string? Message { get; set; }

    [StringLength(100)]
    public string? Website { get; set; }
}
