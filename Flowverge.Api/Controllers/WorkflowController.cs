using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Flowverge.Api.Data;
using Flowverge.Api.Models;

namespace Flowverge.Api.Controllers
{
    [ApiController]
    [Route("api/v1/workflow")]
    public class WorkflowController : ControllerBase
    {
        private readonly FlowvergeDbContext _db;

        public WorkflowController(FlowvergeDbContext db)
        {
            _db = db;
        }

        [HttpGet("dashboard")]
        public async Task<IActionResult> GetDashboard([FromQuery] int workspaceId = 1)
        {
            var allWorkspaces = await _db.Workspaces.OrderBy(w => w.Id).ToListAsync();
            var workspace = allWorkspaces.FirstOrDefault(w => w.Id == workspaceId) ?? allWorkspaces.FirstOrDefault();
            var activeId = workspace?.Id ?? 1;

            var items = await _db.WorkItems
                .Where(w => w.WorkspaceId == activeId)
                .OrderBy(w => w.DueDate)
                .ToListAsync();
            var assets = await _db.BrandAssets
                .Where(a => a.WorkspaceId == activeId)
                .ToListAsync();
            var logs = await _db.ActivityLogs
                .Where(l => l.WorkspaceId == activeId)
                .OrderByDescending(l => l.Timestamp)
                .Take(25)
                .ToListAsync();
            var categories = await _db.WorkspaceCategories
                .Where(c => c.WorkspaceId == activeId)
                .OrderBy(c => c.Id)
                .ToListAsync();

            var summary = new
            {
                totalActive = items.Count(i => i.Stage != "Completed"),
                onTrack = items.Count(i => i.HealthStatus == "OnTrack" && i.Stage != "Completed"),
                needsApproval = items.Count(i => i.Stage == "Approval" || i.HealthStatus == "NeedsApproval"),
                atRisk = items.Count(i => i.HealthStatus == "AtRisk" && i.Stage != "Completed"),
                hoursSavedWeekly = Math.Round(items.Count * 1.4, 1)
            };

            return Ok(new { workspaces = allWorkspaces, workspace, summary, items, assets, logs, categories });
        }

        public record CreateWorkItemDto(
            int WorkspaceId,
            string Title,
            string Channel,
            string BriefSummary,
            string OwnerName,
            string ApproverRole,
            string? SupplierName,
            int DueInDays,
            string? ActorName,
            string? ActorRole);

        [HttpPost("items")]
        public async Task<IActionResult> CreateWorkItem([FromBody] CreateWorkItemDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.Title))
                return BadRequest(new { message = "Campaign or deliverable title is required." });

            var wsId = dto.WorkspaceId > 0 ? dto.WorkspaceId : 1;
            var nextNum = 104 + await _db.WorkItems.CountAsync();
            var refCode = $"FV-{nextNum}";

            var item = new WorkItem
            {
                WorkspaceId = wsId,
                ReferenceCode = refCode,
                Title = dto.Title.Trim(),
                Channel = string.IsNullOrWhiteSpace(dto.Channel) ? "Campaign" : dto.Channel.Trim(),
                BriefSummary = dto.BriefSummary?.Trim() ?? string.Empty,
                Stage = "Intake",
                HealthStatus = "OnTrack",
                OwnerName = string.IsNullOrWhiteSpace(dto.OwnerName) ? "Marketing Team" : dto.OwnerName.Trim(),
                ApproverRole = string.IsNullOrWhiteSpace(dto.ApproverRole) ? "Brand Lead" : dto.ApproverRole.Trim(),
                SupplierName = string.IsNullOrWhiteSpace(dto.SupplierName) ? "Internal Team" : dto.SupplierName.Trim(),
                SupplierDeliverableStatus = string.IsNullOrWhiteSpace(dto.SupplierName) ? "Not Required" : "Awaiting Quote",
                DueDate = DateTime.UtcNow.AddDays(dto.DueInDays > 0 ? dto.DueInDays : 5)
            };

            _db.WorkItems.Add(item);
            _db.ActivityLogs.Add(new ActivityLog
            {
                WorkspaceId = wsId,
                ReferenceCode = refCode,
                ActionType = "Created",
                Description = $"Created new request: '{item.Title}' ({item.Channel})",
                ActorName = dto.ActorName ?? item.OwnerName,
                ActorRole = dto.ActorRole ?? "Team Member",
                Timestamp = DateTime.UtcNow
            });

            await _db.SaveChangesAsync();
            return Ok(item);
        }

        public record ReviewActionDto(bool Approved, bool BrandChecklistPassed, string? Notes, string? ActorName, string? ActorRole);

        [HttpPost("items/{id}/review")]
        public async Task<IActionResult> ReviewItem(int id, [FromBody] ReviewActionDto dto)
        {
            var item = await _db.WorkItems.FindAsync(id);
            if (item == null) return NotFound();

            if (!string.IsNullOrWhiteSpace(dto.ActorName) &&
                dto.ActorRole != "SiteAdmin" &&
                string.Equals(item.OwnerName.Trim(), dto.ActorName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new { message = "Self-approval blocked: a different Brand Lead or Executive must approve this deliverable." });
            }


            item.BrandChecklistPassed = dto.BrandChecklistPassed;
            item.ApprovalNotes = dto.Notes;

            if (dto.Approved)
            {
                item.Stage = string.IsNullOrWhiteSpace(item.SupplierName) || item.SupplierName == "Internal Team"
                    ? "Production"
                    : "SupplierDelivery";
                item.HealthStatus = "OnTrack";
                if (item.Stage == "SupplierDelivery")
                    item.SupplierDeliverableStatus = "Approved & In Production";
            }
            else
            {
                item.Stage = "Production";
                item.HealthStatus = "AtRisk";
            }

            _db.ActivityLogs.Add(new ActivityLog
            {
                WorkspaceId = item.WorkspaceId,
                ReferenceCode = item.ReferenceCode,
                ActionType = dto.Approved ? "Approved" : "ChangesRequested",
                Description = dto.Approved
                    ? $"Approved brand compliance for '{item.Title}' → moved to {item.Stage}"
                    : $"Requested revisions on '{item.Title}' → returned to Production",
                ActorName = dto.ActorName ?? "Brand Lead",
                ActorRole = dto.ActorRole ?? "Brand Lead",
                Timestamp = DateTime.UtcNow
            });

            await _db.SaveChangesAsync();
            return Ok(item);
        }

        public record AdvanceStageDto(string Stage, string? SupplierDeliverableStatus, string? HealthStatus, string? ActorName, string? ActorRole);

        [HttpPatch("items/{id}/stage")]
        public async Task<IActionResult> UpdateStage(int id, [FromBody] AdvanceStageDto dto)
        {
            var item = await _db.WorkItems.FindAsync(id);
            if (item == null) return NotFound();

            if (!string.IsNullOrWhiteSpace(dto.Stage)) item.Stage = dto.Stage;
            if (!string.IsNullOrWhiteSpace(dto.SupplierDeliverableStatus)) item.SupplierDeliverableStatus = dto.SupplierDeliverableStatus;
            if (!string.IsNullOrWhiteSpace(dto.HealthStatus)) item.HealthStatus = dto.HealthStatus;

            var isVendorUpdate = !string.IsNullOrWhiteSpace(dto.SupplierDeliverableStatus);
            _db.ActivityLogs.Add(new ActivityLog
            {
                WorkspaceId = item.WorkspaceId,
                ReferenceCode = item.ReferenceCode,
                ActionType = isVendorUpdate ? "SupplierUpdate" : "StageMoved",
                Description = isVendorUpdate
                    ? $"Updated supplier status on '{item.Title}' to '{dto.SupplierDeliverableStatus}'"
                    : $"Moved '{item.Title}' to stage: {item.Stage}",
                ActorName = dto.ActorName ?? "Workspace User",
                ActorRole = dto.ActorRole ?? "Team Member",
                Timestamp = DateTime.UtcNow
            });

            await _db.SaveChangesAsync();
            return Ok(item);
        }

        public record AssessmentSubmitDto(string CompanyName, string Industry, string Role, string[] FlaggedStages);

        [HttpPost("assessment")]
        public async Task<IActionResult> ApplyAssessment([FromBody] AssessmentSubmitDto dto)
        {
            var name = string.IsNullOrWhiteSpace(dto.CompanyName) ? "New Client Brand" : dto.CompanyName.Trim();
            var flagged = dto.FlaggedStages ?? Array.Empty<string>();
            var snapshot = flagged.Length == 0
                ? "0 of 5 areas flagged: High operational readiness across all stages"
                : $"{flagged.Length} of 5 areas flagged: {string.Join(", ", flagged)}";

            var ws = await _db.Workspaces.FirstOrDefaultAsync(w => w.CompanyName.ToLower() == name.ToLower());
            if (ws == null)
            {
                ws = new Workspace
                {
                    CompanyName = name,
                    Industry = string.IsNullOrWhiteSpace(dto.Industry) ? "Brand & Marketing" : dto.Industry.Trim(),
                    FrictionSnapshot = snapshot
                };
                _db.Workspaces.Add(ws);
                await _db.SaveChangesAsync();

                _db.BrandAssets.Add(new BrandAsset
                {
                    WorkspaceId = ws.Id,
                    Name = $"{ws.CompanyName} Master Brand Guidelines",
                    Category = "Visual Identity",
                    Version = "v1.0",
                    HexOrSpec = "Approved logos, typography & campaign safe-zones"
                });
            }
            else
            {
                ws.Industry = string.IsNullOrWhiteSpace(dto.Industry) ? ws.Industry : dto.Industry.Trim();
                ws.FrictionSnapshot = snapshot;
            }

            var nextNum = 104 + await _db.WorkItems.CountAsync();
            var refCode = $"FV-{nextNum}";
            var topBottleneck = flagged.FirstOrDefault() ?? "Campaign Launch";

            _db.WorkItems.Add(new WorkItem
            {
                WorkspaceId = ws.Id,
                ReferenceCode = refCode,
                Title = $"{ws.CompanyName} — {topBottleneck} Workflow Setup",
                Channel = "Brand Operations",
                BriefSummary = $"Auto-generated from {dto.Role} diagnostic assessment to resolve '{topBottleneck}' bottlenecks.",
                Stage = flagged.Contains("Getting work approved") ? "Approval" : "Intake",
                HealthStatus = flagged.Contains("Getting work approved") ? "NeedsApproval" : "OnTrack",
                OwnerName = dto.Role,
                ApproverRole = "Brand Lead",
                SupplierName = flagged.Contains("Managing suppliers") ? "Preferred Agency Partner" : "Internal Team",
                SupplierDeliverableStatus = flagged.Contains("Managing suppliers") ? "Awaiting Brief" : "Not Required",
                DueDate = DateTime.UtcNow.AddDays(4)
            });

            _db.ActivityLogs.Add(new ActivityLog
            {
                WorkspaceId = ws.Id,
                ReferenceCode = refCode,
                ActionType = "Assessment",
                Description = $"Completed 5-stage diagnostic ({flagged.Length} areas flagged) & seeded starter workflow",
                ActorName = dto.Role,
                ActorRole = dto.Role,
                Timestamp = DateTime.UtcNow
            });

            await _db.SaveChangesAsync();
            return Ok(ws);
        }

        /*public record CreateWorkspaceAdminDto(string CompanyName, string Industry, string AdminName, string AdminEmail);

        [HttpPost("admin/workspaces")]
        public async Task<IActionResult> CreateWorkspaceAdmin([FromBody] CreateWorkspaceAdminDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.CompanyName))
                return BadRequest(new { message = "Company name is required." });

            var ws = new Workspace
            {
                CompanyName = dto.CompanyName.Trim(),
                Industry = string.IsNullOrWhiteSpace(dto.Industry) ? "Brand & Marketing" : dto.Industry.Trim(),
                FrictionSnapshot = "New workspace provisioned by Site Admin"
            };
            _db.Workspaces.Add(ws);
            await _db.SaveChangesAsync();

            _db.BrandAssets.Add(new BrandAsset
            {
                WorkspaceId = ws.Id,
                Name = $"{ws.CompanyName} Core Brand Kit",
                Category = "Visual Identity",
                Version = "v1.0",
                HexOrSpec = "Approved logos, typography & campaign safe-zones",
                UpdatedAt = DateTime.UtcNow
            });

            if (!string.IsNullOrWhiteSpace(dto.AdminEmail))
            {
                _db.Users.Add(new AppUser
                {
                    WorkspaceId = ws.Id,
                    FullName = string.IsNullOrWhiteSpace(dto.AdminName) ? "Brand Lead" : dto.AdminName.Trim(),
                    Email = dto.AdminEmail.Trim().ToLower(),
                    PasswordHash = "2c7b1e7b8d4a0f6c9a5e3b1d7f2c4a8e6b0d9f1a3c5e7b9d1f3a5c7e9b1d3f5a",
                    Role = "BrandLead",
                    RoleLabel = "Brand Lead"
                });
            }

            await _db.SaveChangesAsync();
            return Ok(ws);
        } */
        public record CreateUserAdminDto(
            int WorkspaceId,
            string FullName,
            string Email,
            string Password,
            string Role);

        [HttpPost("admin/users")]
        public async Task<IActionResult> CreateUserAdmin([FromBody] CreateUserAdminDto dto)
        {
            if (dto.WorkspaceId <= 0 || string.IsNullOrWhiteSpace(dto.FullName) || string.IsNullOrWhiteSpace(dto.Email))
                return BadRequest(new { message = "Organization, full name, and email are required." });

            var cleanEmail = dto.Email.Trim().ToLower();
            if (await _db.Users.AnyAsync(u => u.Email.ToLower() == cleanEmail))
                return BadRequest(new { message = "A user with this email already exists." });

            var roleLabels = new System.Collections.Generic.Dictionary<string, string>
            {
                ["BrandLead"] = "Brand Lead",
                ["Executive"] = "CMO / Executive",
                ["MarketingOps"] = "Marketing Ops & Dev",
                ["Supplier"] = "External Supplier"
            };

            var rawPassword = string.IsNullOrWhiteSpace(dto.Password) ? "Flowverge123!" : dto.Password;
            var user = new AppUser
            {
                WorkspaceId = dto.WorkspaceId,
                FullName = dto.FullName.Trim(),
                Email = cleanEmail,
                PasswordHash = AuthController.HashPassword(rawPassword),
                Role = roleLabels.ContainsKey(dto.Role) ? dto.Role : "MarketingOps",
                RoleLabel = roleLabels.TryGetValue(dto.Role, out var lbl) ? lbl : "Marketing Ops & Dev"
            };

            _db.Users.Add(user);
            await _db.SaveChangesAsync();

            return Ok(new { user.Id, user.FullName, user.Email, user.WorkspaceId, user.Role, user.RoleLabel });
        }

        public record CreateWorkspaceAdminDto(
            string CompanyName,
            string Industry,
            string AdminName,
            string AdminEmail,
            string? CategoryPreset,
            string? CustomCategories);

        [HttpPost("admin/workspaces")]
        public async Task<IActionResult> CreateWorkspaceAdmin([FromBody] CreateWorkspaceAdminDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.CompanyName))
                return BadRequest(new { message = "Company name is required." });

            var ws = new Workspace
            {
                CompanyName = dto.CompanyName.Trim(),
                Industry = string.IsNullOrWhiteSpace(dto.Industry) ? "Brand & Marketing" : dto.Industry.Trim(),
                FrictionSnapshot = "New workspace provisioned by Site Admin"
            };
            _db.Workspaces.Add(ws);
            await _db.SaveChangesAsync();

            // Seed chosen categories for this company
            var preset = dto.CategoryPreset ?? "BrandRetail";
            if (preset == "TechWeb" || preset == "FullSuite")
            {
                _db.WorkspaceCategories.AddRange(
                    new WorkspaceCategory { WorkspaceId = ws.Id, Name = "Website UI & Landing Pages", DefaultSlaDays = 5 },
                    new WorkspaceCategory { WorkspaceId = ws.Id, Name = "Booking & API Integration", DefaultSlaDays = 10 },
                    new WorkspaceCategory { WorkspaceId = ws.Id, Name = "SEO, Analytics & Email Flows", DefaultSlaDays = 3 },
                    new WorkspaceCategory { WorkspaceId = ws.Id, Name = "Bug Fix & QA Polish", DefaultSlaDays = 2 }
                );
            }
            if (preset == "BrandRetail" || preset == "FullSuite")
            {
                _db.WorkspaceCategories.AddRange(
                    new WorkspaceCategory { WorkspaceId = ws.Id, Name = "Paid Media & Social", DefaultSlaDays = 3 },
                    new WorkspaceCategory { WorkspaceId = ws.Id, Name = "Print & Retail Display", DefaultSlaDays = 7 },
                    new WorkspaceCategory { WorkspaceId = ws.Id, Name = "Packaging", DefaultSlaDays = 14 },
                    new WorkspaceCategory { WorkspaceId = ws.Id, Name = "Sales Enablement", DefaultSlaDays = 5 }
                );
            }
            if (!string.IsNullOrWhiteSpace(dto.CustomCategories))
            {
                foreach (var raw in dto.CustomCategories.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var clean = raw.Trim();
                    if (!string.IsNullOrEmpty(clean))
                        _db.WorkspaceCategories.Add(new WorkspaceCategory { WorkspaceId = ws.Id, Name = clean, DefaultSlaDays = 5 });
                }
            }

            _db.BrandAssets.Add(new BrandAsset
            {
                WorkspaceId = ws.Id,
                Name = $"{ws.CompanyName} Core Brand Kit",
                Category = "Visual Identity",
                Version = "v1.0",
                HexOrSpec = "Approved logos, typography & campaign safe-zones",
                UpdatedAt = DateTime.UtcNow
            });

            if (!string.IsNullOrWhiteSpace(dto.AdminEmail))
            {
                _db.Users.Add(new AppUser
                {
                    WorkspaceId = ws.Id,
                    FullName = string.IsNullOrWhiteSpace(dto.AdminName) ? "Brand Lead" : dto.AdminName.Trim(),
                    Email = dto.AdminEmail.Trim().ToLower(),
                    PasswordHash = AuthController.HashPassword("Flowverge123!"),
                    Role = "BrandLead",
                    RoleLabel = "Brand Lead"
                });
            }

            await _db.SaveChangesAsync();
            return Ok(ws);
        }


    }
}

