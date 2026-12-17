using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Flowverge.Api.Models
{
    public class Workspace
    {
        [Key]
        public int Id { get; set; }
        public string CompanyName { get; set; } = string.Empty;
        public string Industry { get; set; } = string.Empty;
        public string FrictionSnapshot { get; set; } = string.Empty;
    }

    public class WorkItem
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; } = 1;
        public string ReferenceCode { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Channel { get; set; } = string.Empty; // Social, Print, Paid Media, Packaging, Event
        public string BriefSummary { get; set; } = string.Empty;

        // Flowverge 5-Stage Lifecycle:
        // "Intake" -> "Approval" -> "Production" -> "SupplierDelivery" -> "Completed"
        public string Stage { get; set; } = "Intake";

        // Executive Health Lens: "OnTrack", "NeedsApproval", "AtRisk"
        public string HealthStatus { get; set; } = "OnTrack";

        public string OwnerName { get; set; } = string.Empty;
        public string ApproverRole { get; set; } = "Brand Lead";
        public bool BrandChecklistPassed { get; set; }
        public string? ApprovalNotes { get; set; }

        // Supplier & Delivery Tracking
        public string? SupplierName { get; set; }
        public string? SupplierDeliverableStatus { get; set; } // "Not Required", "Awaiting Quote", "In Proofing", "Dispatched", "Delivered"

        public DateTime DueDate { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public class BrandAsset
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; } = 1;
        public string Name { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty; // Logo Pack, Typography, Tone & Copy, Campaign Template
        public string Version { get; set; } = "v1.0";
        public string HexOrSpec { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    public class AppUser
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string PasswordHash { get; set; } = string.Empty;
        public string Role { get; set; } = "BrandLead"; // BrandLead, Executive, MarketingOps, Supplier
        public string RoleLabel { get; set; } = "Brand Lead";
    }

    public class ActivityLog
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public string ReferenceCode { get; set; } = string.Empty;
        public string ActionType { get; set; } = string.Empty; // Created, Approved, ChangesRequested, StageMoved, SupplierUpdate, Assessment
        public string Description { get; set; } = string.Empty;
        public string ActorName { get; set; } = string.Empty;
        public string ActorRole { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    public class WorkspaceCategory
    {
        [Key]
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public string Name { get; set; } = string.Empty;
        public int DefaultSlaDays { get; set; } = 5;
    }



}
