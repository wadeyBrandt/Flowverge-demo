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

            var summary = new
            {
                totalActive = items.Count(i => i.Stage != "Completed"),
                onTrack = items.Count(i => i.HealthStatus == "OnTrack" && i.Stage != "Completed"),
                needsApproval = items.Count(i => i.Stage == "Approval" || i.HealthStatus == "NeedsApproval"),
                atRisk = items.Count(i => i.HealthStatus == "AtRisk" && i.Stage != "Completed"),
                hoursSavedWeekly = Math.Round(items.Count * 1.4, 1)
            };

            return Ok(new { workspaces = allWorkspaces, workspace, summary, items, assets });
        }


        public record CreateWorkItemDto(
            int WorkspaceId,
            string Title,
            string Channel,
            string BriefSummary,
            string OwnerName,
            string ApproverRole,
            string? SupplierName,
            int DueInDays);

        [HttpPost("items")]
        public async Task<IActionResult> CreateWorkItem([FromBody] CreateWorkItemDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.Title))
                return BadRequest(new { message = "Campaign or deliverable title is required." });

            var wsId = dto.WorkspaceId > 0 ? dto.WorkspaceId : 1;
            var nextNum = 104 + await _db.WorkItems.CountAsync();
            var item = new WorkItem
            {
                WorkspaceId = wsId,
                ReferenceCode = $"FV-{nextNum}",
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
            await _db.SaveChangesAsync();
            return Ok(item);
        }


        public record ReviewActionDto(bool Approved, bool BrandChecklistPassed, string? Notes);

        [HttpPost("items/{id}/review")]
        public async Task<IActionResult> ReviewItem(int id, [FromBody] ReviewActionDto dto)
        {
            var item = await _db.WorkItems.FindAsync(id);
            if (item == null) return NotFound();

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

            await _db.SaveChangesAsync();
            return Ok(item);
        }

        public record AdvanceStageDto(string Stage, string? SupplierDeliverableStatus, string? HealthStatus);

        [HttpPatch("items/{id}/stage")]
        public async Task<IActionResult> UpdateStage(int id, [FromBody] AdvanceStageDto dto)
        {
            var item = await _db.WorkItems.FindAsync(id);
            if (item == null) return NotFound();

            if (!string.IsNullOrWhiteSpace(dto.Stage)) item.Stage = dto.Stage;
            if (!string.IsNullOrWhiteSpace(dto.SupplierDeliverableStatus)) item.SupplierDeliverableStatus = dto.SupplierDeliverableStatus;
            if (!string.IsNullOrWhiteSpace(dto.HealthStatus)) item.HealthStatus = dto.HealthStatus;

            await _db.SaveChangesAsync();
            return Ok(item);
        }

        public record AssessmentSubmitDto(
            string CompanyName,
            string Industry,
            string Role,
            string[] FlaggedStages);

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
            var topBottleneck = flagged.FirstOrDefault() ?? "Campaign Launch";

            _db.WorkItems.Add(new WorkItem
            {
                WorkspaceId = ws.Id,
                ReferenceCode = $"FV-{nextNum}",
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

            await _db.SaveChangesAsync();
            return Ok(ws);
        }

    }
}
