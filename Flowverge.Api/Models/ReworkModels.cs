using System;
using System.ComponentModel.DataAnnotations;

namespace Flowverge.Api.Models
{
    // The two assumptions that turn "revision rounds" into hours and rand, one row per organisation.
    // No row means the defaults (3 hours per round, R450 per hour, excluding VAT).
    public class ReworkSetting
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public decimal HoursPerRound { get; set; }
        public decimal HourlyRate { get; set; }
        public string UpdatedBy { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
