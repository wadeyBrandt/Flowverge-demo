using System;
using System.ComponentModel.DataAnnotations;

namespace Flowverge.Api.Models
{
    // One uploaded version (v1, v2, v3...) of a deliverable's proof.
    public class ProofRound
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public int WorkItemId { get; set; }
        public int VersionNumber { get; set; } = 1;
        public string Notes { get; set; } = string.Empty;          // "What changed in this version"
        public string? LinkUrl { get; set; }                       // Figma / Drive / SharePoint / PDF link
        public bool HasImage { get; set; }
        // "InReview", "ChangesRequested", "Approved", "Superseded"
        public string Status { get; set; } = "InReview";
        public string UploadedBy { get; set; } = string.Empty;
        public string UploadedByRole { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public string? DecidedBy { get; set; }
        public DateTime? DecidedAt { get; set; }
        public string? DecisionNote { get; set; }
    }

    // The artwork itself, kept in its own table so listing versions stays fast.
    public class ProofImage
    {
        [Key]
        public int Id { get; set; }
        public int ProofRoundId { get; set; }
        public string ContentType { get; set; } = "image/jpeg";
        public byte[] Bytes { get; set; } = Array.Empty<byte>();
    }

    // A review comment. Top-level comments can carry a pin on the image and can be resolved.
    // Replies point at their parent through ParentCommentId (one level only).
    public class ProofComment
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public int WorkItemId { get; set; }
        public int ProofRoundId { get; set; }
        public int? ParentCommentId { get; set; }
        public string Body { get; set; } = string.Empty;
        public string AuthorName { get; set; } = string.Empty;
        public string AuthorRole { get; set; } = string.Empty;
        public double? PinX { get; set; }                          // 0-100 (% across the image)
        public double? PinY { get; set; }                          // 0-100 (% down the image)
        public int? PinNumber { get; set; }
        public bool IsResolved { get; set; }
        public string? ResolvedBy { get; set; }
        public DateTime? ResolvedAt { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
