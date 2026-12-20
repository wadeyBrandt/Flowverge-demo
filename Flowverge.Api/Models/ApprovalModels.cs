using System;
using System.ComponentModel.DataAnnotations;

namespace Flowverge.Api.Models
{
    // One approval rule: "when a NEW request looks like this, these people must approve it, in this order".
    // Rules are checked from top to bottom (lowest Priority first). The first rule that matches is used.
    public class ApprovalRule
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;
        public int Priority { get; set; }

        // --- conditions: every condition that is filled in must match ---
        public decimal? MinBudget { get; set; }                    // budget is at least this amount
        public string Categories { get; set; } = string.Empty;     // pipe-separated; empty = any category
        public string SupplierMode { get; set; } = "Any";          // Any | External | Internal
        public string Keywords { get; set; } = string.Empty;       // pipe-separated; the title or brief mentions any of them
        public int? MaxDueDays { get; set; }                       // due within this many days (rush work)

        // --- the route: roles in order, pipe-separated, e.g. "BrandLead|Executive" ---
        public string Steps { get; set; } = string.Empty;

        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // Created together with every new request. It is a SNAPSHOT: later changes to a rule never alter
    // a request that is already in progress. An empty Steps value means "no rule matched", and the
    // original behaviour applies (a Brand Lead or CMO / Executive approves).
    public class ApprovalPlan
    {
        [Key]
        public int Id { get; set; }
        public int WorkItemId { get; set; }
        public int WorkspaceId { get; set; }
        public decimal? Budget { get; set; }
        public int? RuleId { get; set; }
        public string RuleName { get; set; } = string.Empty;
        public string Steps { get; set; } = string.Empty;
        public int CurrentStep { get; set; }                       // 0 = waiting for the first step
        public string Status { get; set; } = "Pending";            // Pending | Approved | ChangesRequested
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // One row for every approved step. Used to enforce "a different person approves each step".
    public class ApprovalDecision
    {
        [Key]
        public int Id { get; set; }
        public int WorkItemId { get; set; }
        public int StepIndex { get; set; }
        public string StepRole { get; set; } = string.Empty;
        public string DecidedBy { get; set; } = string.Empty;
        public int DecidedByUserId { get; set; }
        public string DecidedByRole { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
        public DateTime DecidedAt { get; set; } = DateTime.UtcNow;
    }
}
