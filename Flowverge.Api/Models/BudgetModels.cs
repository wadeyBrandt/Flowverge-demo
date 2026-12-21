using System;
using System.ComponentModel.DataAnnotations;

namespace Flowverge.Api.Models
{
    // The actual cost of one request (what the supplier really charged). The PLANNED budget is not here:
    // it is the figure approved with the request and stays on its approval route (ApprovalPlans.Budget).
    // All amounts are in rand, EXCLUDING VAT.
    public class WorkItemCost
    {
        [Key]
        public int Id { get; set; }
        public int WorkItemId { get; set; }
        public int WorkspaceId { get; set; }
        public decimal ActualCost { get; set; }
        public string Note { get; set; } = string.Empty;
        public string UpdatedBy { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    // The money set aside for a whole campaign (rand, excluding VAT).
    public class CampaignBudget
    {
        [Key]
        public int Id { get; set; }
        public int CampaignId { get; set; }
        public int WorkspaceId { get; set; }
        public decimal Amount { get; set; }
        public string UpdatedBy { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
