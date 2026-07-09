using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Telexi.Models
{
    public class Booking
    {
        [Key]
        public int Id { get; set; }

        [StringLength(20)]
        public string? BookingCode { get; set; }

        [Required(ErrorMessage = "Full Name is required")]
        [StringLength(100)]
        public string CustomerName { get; set; } = string.Empty;

        public int? Age { get; set; }

        [StringLength(20)]
        public string? Gender { get; set; }

        [Required(ErrorMessage = "Phone Number is required")]
        [Phone]
        [StringLength(20)]
        public string PhoneNumber { get; set; } = string.Empty;

        [Required(ErrorMessage = "Pickup Location is required")]
        public string PickupLocation { get; set; } = string.Empty;

        [Required(ErrorMessage = "Dropoff Location is required")]
        public string DropoffLocation { get; set; } = string.Empty;

        [Column(TypeName = "decimal(18, 2)")]
        public decimal DistanceKm { get; set; }

        [Column(TypeName = "decimal(18, 2)")]
        public decimal EstimatedPrice { get; set; }

        [Required]
        [StringLength(50)]
        public string ServiceType { get; set; } = string.Empty;

        public DateTime? PickupTime { get; set; }

        public bool IsScheduled { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }
}
