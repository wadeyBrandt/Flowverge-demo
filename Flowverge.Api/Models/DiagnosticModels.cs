using System;
using System.ComponentModel.DataAnnotations;

namespace Flowverge.Api.Models
{
    // One row each time an organisation completes (or re-runs) the diagnostic.
    // The FIRST row for an organisation is its baseline for the before-and-after comparison.
    public class WorkspaceDiagnostic
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public string Industry { get; set; } = string.Empty;
        public string Respondent { get; set; } = string.Empty;
        // The flagged area names, joined with "|"
        public string FlaggedAreas { get; set; } = string.Empty;

        // Snapshot of the workspace at the time of the diagnostic
        public int BaselineActive { get; set; }
        public int BaselineOnTrack { get; set; }
        public int BaselineOverdue { get; set; }
        public int BaselineAwaiting { get; set; }
        public int BaselineDelivered { get; set; }

        public string CompletedBy { get; set; } = string.Empty;
        public string CompletedByRole { get; set; } = string.Empty;
        public DateTime CompletedAt { get; set; } = DateTime.UtcNow;
    }
}
