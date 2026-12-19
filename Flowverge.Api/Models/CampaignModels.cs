using System;
using System.ComponentModel.DataAnnotations;

namespace Flowverge.Api.Models
{
    // A campaign groups several deliverables (e.g. "Summer Cape Winelands Launch").
    public class Campaign
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Goal { get; set; } = string.Empty;
        // "Planning", "Active", "OnHold", "Completed"
        public string Status { get; set; } = "Planning";
        public DateTime? StartDate { get; set; }
        public DateTime? LaunchDate { get; set; }
        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // Links one deliverable (work item) to one campaign. A deliverable is in at most one campaign.
    // A separate table is used so the existing WorkItems table does not have to change.
    public class CampaignItem
    {
        [Key]
        public int Id { get; set; }
        public int CampaignId { get; set; }
        public int WorkItemId { get; set; }
    }
}
