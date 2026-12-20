using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Flowverge.Api.Data;
using Flowverge.Api.Models;
using Flowverge.Api.Security;

namespace Flowverge.Api.Controllers
{
    [ApiController]
    [Route("api/v1/diagnostic")]
    // Suppliers never see the diagnostic. Site Admin is the only role that can look across organisations.
    [FvAuthorize(FvRoles.MarketingOps, FvRoles.BrandLead, FvRoles.Executive, FvRoles.SiteAdmin)]
    public class DiagnosticController : ControllerBase
    {
        private readonly FlowvergeDbContext _db;

        // The five areas, exactly as the page sends them
        private static readonly string[] Areas =
        {
            "Getting work started",
            "Getting work approved",
            "Keeping brand materials consistent",
            "Keeping work moving",
            "Managing suppliers"
        };

        private const string ChecklistAssetName = "Pre-approval brand checklist";

        public DiagnosticController(FlowvergeDbContext db)
        {
            _db = db;
        }

        private FvUser Me => FvAuth.Current(HttpContext)!;

        private static object Shape(WorkspaceDiagnostic d)
        {
            return new
            {
                d.Id,
                d.WorkspaceId,
                completedAt = d.CompletedAt,
                completedBy = d.CompletedBy,
                completedByRole = d.CompletedByRole,
                industry = d.Industry,
                respondent = d.Respondent,
                flaggedAreas = (d.FlaggedAreas ?? string.Empty)
                    .Split('|', StringSplitOptions.RemoveEmptyEntries),
                metrics = new
                {
                    active = d.BaselineActive,
                    onTrack = d.BaselineOnTrack,
                    overdue = d.BaselineOverdue,
                    awaiting = d.BaselineAwaiting,
                    delivered = d.BaselineDelivered
                }
            };
        }

        // The latest answers plus the original baseline for one organisation
        [HttpGet("")]
        public async Task<IActionResult> Get([FromQuery] int workspaceId = 0)
        {
            var me = Me;
            var wsId = (me.Role == FvRoles.SiteAdmin && workspaceId > 0) ? workspaceId : me.WorkspaceId;

            var rows = await _db.WorkspaceDiagnostics
                .AsNoTracking()
                .Where(d => d.WorkspaceId == wsId)
                .OrderBy(d => d.CompletedAt)
                .ThenBy(d => d.Id)
                .ToListAsync();

            if (rows.Count == 0) return Ok(new { workspaceId = wsId, exists = false });

            return Ok(new
            {
                workspaceId = wsId,
                exists = true,
                runs = rows.Count,
                baseline = Shape(rows.First()),
                latest = Shape(rows.Last())
            });
        }

        // Site Admin: which organisations have been through the diagnostic
        [HttpGet("all")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> GetAll()
        {
            var rows = await _db.WorkspaceDiagnostics.AsNoTracking().ToListAsync();
            var summary = rows
                .GroupBy(r => r.WorkspaceId)
                .Select(g =>
                {
                    var last = g.OrderByDescending(r => r.CompletedAt).ThenByDescending(r => r.Id).First();
                    return new
                    {
                        workspaceId = g.Key,
                        runs = g.Count(),
                        lastCompletedAt = last.CompletedAt,
                        flagged = (last.FlaggedAreas ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries).Length
                    };
                })
                .ToList();
            return Ok(summary);
        }

        public record SaveDto(
            int? WorkspaceId,
            string? NewCompanyName,
            string? Industry,
            string? Role,
            string[]? FlaggedAreas,
            bool CreateStarterCard);

        // Save the answers and set the workspace up. Safe to run again: nothing is duplicated.
        [HttpPost("")]
        public async Task<IActionResult> Save([FromBody] SaveDto dto)
        {
            var me = Me;
            var isAdmin = me.Role == FvRoles.SiteAdmin;

            var flagged = (dto.FlaggedAreas ?? Array.Empty<string>())
                .Select(a => (a ?? string.Empty).Trim())
                .Where(a => Areas.Contains(a))
                .Distinct()
                .ToArray();

            var industry = FvAuth.Clip(dto.Industry, 100);
            var respondent = FvAuth.Clip(dto.Role, 60);
            if (respondent.Length == 0) respondent = me.RoleLabel;

            // ---- which organisation ----
            Workspace? ws = null;
            var created = false;

            if (isAdmin)
            {
                if (dto.WorkspaceId.HasValue && dto.WorkspaceId.Value > 0)
                {
                    ws = await _db.Workspaces.FirstOrDefaultAsync(w => w.Id == dto.WorkspaceId.Value);
                    if (ws == null) return BadRequest(new { message = "That organisation does not exist." });
                }
                else
                {
                    var name = FvAuth.Clip(dto.NewCompanyName, 120);
                    if (name.Length == 0) return BadRequest(new { message = "Enter the organisation's name." });

                    var lowered = name.ToLower();
                    ws = await _db.Workspaces.FirstOrDefaultAsync(w => w.CompanyName.ToLower() == lowered);
                    if (ws == null)
                    {
                        ws = new Workspace
                        {
                            CompanyName = name,
                            Industry = industry.Length == 0 ? "Brand & Marketing" : industry,
                            FrictionSnapshot = "New workspace provisioned by Site Admin"
                        };
                        _db.Workspaces.Add(ws);
                        await _db.SaveChangesAsync();
                        created = true;
                    }
                }
            }
            else
            {
                ws = await _db.Workspaces.FirstOrDefaultAsync(w => w.Id == me.WorkspaceId);
                if (ws == null) return NotFound(new { message = "Your organisation could not be found." });
            }

            // ---- workspace banner ----
            if (industry.Length > 0) ws.Industry = industry;
            ws.FrictionSnapshot = flagged.Length == 0
                ? "0 of 5 areas flagged: High operational readiness across all stages"
                : $"{flagged.Length} of 5 areas flagged: {string.Join(", ", flagged)}";

            // ---- baseline numbers, taken before anything new is added ----
            var existing = await _db.WorkItems.AsNoTracking().Where(w => w.WorkspaceId == ws.Id).ToListAsync();
            var now = DateTime.UtcNow;
            var active = existing.Where(i => i.Stage != "Completed").ToList();

            var diagnostic = new WorkspaceDiagnostic
            {
                WorkspaceId = ws.Id,
                Industry = ws.Industry,
                Respondent = respondent,
                FlaggedAreas = string.Join("|", flagged),
                BaselineActive = active.Count,
                BaselineOnTrack = active.Count(i => i.HealthStatus == "OnTrack" && i.DueDate >= now),
                BaselineOverdue = active.Count(i => i.DueDate < now),
                BaselineAwaiting = active.Count(i => i.Stage == "Approval"),
                BaselineDelivered = existing.Count(i => i.Stage == "Completed"),
                CompletedBy = FvAuth.ShortName(me.FullName),
                CompletedByRole = me.RoleLabel,
                CompletedAt = now
            };
            _db.WorkspaceDiagnostics.Add(diagnostic);

            var actions = new List<string>();
            if (created) actions.Add($"Created the organisation {ws.CompanyName}");
            actions.Add($"Saved the diagnostic ({flagged.Length} of 5 areas flagged)");

            // ---- area 3: a brand checklist in Brand Guardrails ----
            if (flagged.Contains("Keeping brand materials consistent"))
            {
                var hasChecklist = await _db.BrandAssets.AnyAsync(a => a.WorkspaceId == ws.Id && a.Name == ChecklistAssetName);
                if (!hasChecklist)
                {
                    _db.BrandAssets.Add(new BrandAsset
                    {
                        WorkspaceId = ws.Id,
                        Name = ChecklistAssetName,
                        Category = "Visual Identity",
                        Version = "v1.0",
                        HexOrSpec = "Correct logo version · Approved colours · Approved fonts · Tone of voice · Legal line and disclaimers",
                        UpdatedAt = now
                    });
                    actions.Add("Added a pre-approval brand checklist to Brand Guardrails");
                }
            }

            // ---- a starter request (only once per organisation) ----
            string? starterRef = null;
            var hasStarter = await _db.WorkItems.AnyAsync(w => w.WorkspaceId == ws.Id && w.Channel == "Brand Operations");
            if (dto.CreateStarterCard && !hasStarter)
            {
                var allCodes = await _db.WorkItems.AsNoTracking().Select(w => w.ReferenceCode).ToListAsync();
                var max = 103;
                foreach (var code in allCodes)
                {
                    if (code != null && code.StartsWith("FV-", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(code.Substring(3), out var n) && n > max) max = n;
                }
                starterRef = $"FV-{max + 1}";

                var approvals = flagged.Contains("Getting work approved");
                var suppliers = flagged.Contains("Managing suppliers");
                var top = flagged.FirstOrDefault() ?? "Campaign Launch";

                _db.WorkItems.Add(new WorkItem
                {
                    WorkspaceId = ws.Id,
                    ReferenceCode = starterRef,
                    Title = $"{ws.CompanyName} — {top} Workflow Setup",
                    Channel = "Brand Operations",
                    BriefSummary = $"Created from the {respondent} diagnostic to work through '{top}'.",
                    Stage = approvals ? "Approval" : "Intake",
                    HealthStatus = approvals ? "NeedsApproval" : "OnTrack",
                    OwnerName = respondent,
                    ApproverRole = "Brand Lead",
                    SupplierName = suppliers ? "Preferred Agency Partner" : "Internal Team",
                    SupplierDeliverableStatus = suppliers ? "Awaiting Brief" : "Not Required",
                    DueDate = now.AddDays(4)
                });
                actions.Add(approvals
                    ? $"Added starter request {starterRef} in Brand Approval"
                    : $"Added starter request {starterRef} in Getting Started");
            }
            else if (dto.CreateStarterCard && hasStarter)
            {
                actions.Add("A starter request already exists, so no new one was added");
            }

            _db.ActivityLogs.Add(new ActivityLog
            {
                WorkspaceId = ws.Id,
                ReferenceCode = starterRef ?? "DIAG",
                ActionType = "Assessment",
                Description = $"Completed the diagnostic ({flagged.Length} of 5 areas flagged)" + (starterRef != null ? " and added a starter request" : string.Empty),
                ActorName = FvAuth.ShortName(me.FullName),
                ActorRole = me.RoleLabel,
                Timestamp = now
            });

            await _db.SaveChangesAsync();

            return Ok(new
            {
                workspace = ws,
                created,
                starterRef,
                actions,
                diagnostic = Shape(diagnostic)
            });
        }
    }
}
