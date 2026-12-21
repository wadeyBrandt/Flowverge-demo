using System;
using System.ComponentModel.DataAnnotations;
namespace Flowverge.Api.Models
{
    // One row per withdrawn request. It remembers where the request was, so a Site Admin can restore it.
    // The table is created automatically the first time it is needed (see WithdrawController.EnsureTableAsync).
    public class WorkItemWithdrawal
    {
        [Key]
        public int Id { get; set; }
        public int WorkItemId { get; set; }
        public int WorkspaceId { get; set; }
        public string PreviousStage { get; set; } = string.Empty;
        public string PreviousHealth { get; set; } = string.Empty;
        public string PreviousPlanStatus { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string WithdrawnBy { get; set; } = string.Empty;
        public int WithdrawnByUserId { get; set; }
        public string WithdrawnByRole { get; set; } = string.Empty;
        public DateTime WithdrawnAt { get; set; } = DateTime.UtcNow;
    }
}
