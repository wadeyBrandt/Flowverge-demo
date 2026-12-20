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
    [Route("api/v1/approvals")]
    [FvAuthorize] // signed-in users only; stricter role rules are on each action
    public class ApprovalController : ControllerBase
    {
        private readonly FlowvergeDbContext _db;

        private static readonly string[] SupplierModes = { "Any", "External", "Internal" };

        public ApprovalController(FlowvergeDbContext db)
        {
            _db = db;
        }

        private FvUser Me => FvAuth.Current(HttpContext)!;

        // Everyone works in their own organisation. Only a Site Admin may choose another one.
        private int ScopeWorkspace(int? requested)
        {
            var me = Me;
            return (me.Role == FvRoles.SiteAdmin && requested.HasValue && requested.Value > 0)
                ? requested.Value
                : me.WorkspaceId;
        }

        private static object Shape(ApprovalRule r)
        {
            var steps = FvApproval.Split(r.Steps);
            return new
            {
                r.Id,
                r.WorkspaceId,
                r.Name,
                r.IsActive,
                r.Priority,
                r.MinBudget,
                categories = FvApproval.Split(r.Categories),
                r.SupplierMode,
                keywords = FvApproval.Split(r.Keywords),
                r.MaxDueDays,
                steps,
                stepLabels = steps.Select(s => FvApproval.Label(s)).ToArray()
            };
        }

        // ------------------------------------------------------------------
        // Read the rules: Site Admin, Brand Lead, CMO / Executive and Legal (read-only for all but Site Admin)
        // ------------------------------------------------------------------
        [HttpGet("rules")]
        [FvAuthorize(FvRoles.SiteAdmin, FvRoles.BrandLead, FvRoles.Executive, FvApproval.LegalRole)]
        public async Task<IActionResult> GetRules([FromQuery] int workspaceId = 0)
        {
            var wsId = ScopeWorkspace(workspaceId);
            var rules = await _db.ApprovalRules
                .AsNoTracking()
                .Where(r => r.WorkspaceId == wsId)
                .OrderBy(r => r.Priority)
                .ThenBy(r => r.Id)
                .ToListAsync();

            return Ok(new
            {
                workspaceId = wsId,
                canEdit = Me.Role == FvRoles.SiteAdmin,
                rules = rules.Select(r => Shape(r)).ToList()
            });
        }

        // ------------------------------------------------------------------
        // Create / edit / delete / reorder: Site Admin only
        // ------------------------------------------------------------------
        public record RuleDto(
            int? WorkspaceId,
            string? Name,
            bool? IsActive,
            decimal? MinBudget,
            string[]? Categories,
            string? SupplierMode,
            string[]? Keywords,
            int? MaxDueDays,
            string[]? Steps);

        private static string[] Clean(string[]? values, int max, int length)
        {
            return (values ?? Array.Empty<string>())
                .Select(v => FvAuth.Clip(v, length).Replace("|", " ").Trim())
                .Where(v => v.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(max)
                .ToArray();
        }

        // Checks the form and copies it onto the rule. Returns a message when something is wrong.
        private static string? Apply(RuleDto dto, ApprovalRule rule)
        {
            var name = FvAuth.Clip(dto.Name, 120);
            if (name.Length == 0) return "Give the rule a name.";

            var steps = (dto.Steps ?? Array.Empty<string>())
                .Select(s => (s ?? string.Empty).Trim())
                .Where(s => s.Length > 0)
                .ToArray();
            if (steps.Length == 0) return "Choose at least one approval step.";
            if (steps.Length > FvApproval.MaxSteps) return "A rule can have at most 4 approval steps.";
            if (steps.Any(s => !FvApproval.StepRoles.Contains(s))) return "Unknown approver role.";

            decimal? minBudget = null;
            if (dto.MinBudget.HasValue)
            {
                if (dto.MinBudget.Value < 0 || dto.MinBudget.Value > 1_000_000_000m)
                    return "The budget threshold must be between 0 and 1 000 000 000.";
                minBudget = Math.Round(dto.MinBudget.Value, 2);
            }

            int? maxDue = null;
            if (dto.MaxDueDays.HasValue)
            {
                if (dto.MaxDueDays.Value < 1 || dto.MaxDueDays.Value > 365)
                    return "Due within must be between 1 and 365 days.";
                maxDue = dto.MaxDueDays.Value;
            }

            var mode = (dto.SupplierMode ?? "Any").Trim();
            if (!SupplierModes.Contains(mode)) return "Unknown supplier option.";

            rule.Name = name;
            rule.IsActive = dto.IsActive ?? true;
            rule.MinBudget = minBudget;
            rule.Categories = string.Join("|", Clean(dto.Categories, 12, 100));
            rule.SupplierMode = mode;
            rule.Keywords = string.Join("|", Clean(dto.Keywords, 10, 40));
            rule.MaxDueDays = maxDue;
            rule.Steps = string.Join("|", steps);
            return null;
        }

        [HttpPost("rules")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> CreateRule([FromBody] RuleDto dto)
        {
            var wsId = ScopeWorkspace(dto.WorkspaceId);
            if (!await _db.Workspaces.AnyAsync(w => w.Id == wsId))
                return BadRequest(new { message = "That organisation does not exist." });

            var existing = await _db.ApprovalRules.Where(r => r.WorkspaceId == wsId).ToListAsync();
            if (existing.Count >= FvApproval.MaxRulesPerWorkspace)
                return BadRequest(new { message = "This organisation already has the maximum of 25 rules." });

            var rule = new ApprovalRule
            {
                WorkspaceId = wsId,
                CreatedBy = FvAuth.ShortName(Me.FullName),
                CreatedAt = DateTime.UtcNow
            };
            var error = Apply(dto, rule);
            if (error != null) return BadRequest(new { message = error });

            if (existing.Any(r => string.Equals(r.Name, rule.Name, StringComparison.OrdinalIgnoreCase)))
                return BadRequest(new { message = "A rule with this name already exists." });

            rule.Priority = existing.Count == 0 ? 1 : existing.Max(r => r.Priority) + 1;
            _db.ApprovalRules.Add(rule);
            await _db.SaveChangesAsync();
            return Ok(Shape(rule));
        }

        [HttpPut("rules/{id:int}")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> UpdateRule(int id, [FromBody] RuleDto dto)
        {
            var rule = await _db.ApprovalRules.FirstOrDefaultAsync(r => r.Id == id);
            if (rule == null || !FvAuth.CanAccessWorkspace(Me, rule.WorkspaceId))
                return NotFound(new { message = "Rule not found." });

            var error = Apply(dto, rule);
            if (error != null) return BadRequest(new { message = error });

            var others = await _db.ApprovalRules
                .Where(r => r.WorkspaceId == rule.WorkspaceId && r.Id != id)
                .ToListAsync();
            if (others.Any(r => string.Equals(r.Name, rule.Name, StringComparison.OrdinalIgnoreCase)))
                return BadRequest(new { message = "A rule with this name already exists." });

            await _db.SaveChangesAsync();
            return Ok(Shape(rule));
        }

        // Requests already in progress keep the route they started with, so deleting a rule never changes them.
        [HttpDelete("rules/{id:int}")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> DeleteRule(int id)
        {
            var rule = await _db.ApprovalRules.FirstOrDefaultAsync(r => r.Id == id);
            if (rule == null || !FvAuth.CanAccessWorkspace(Me, rule.WorkspaceId))
                return NotFound(new { message = "Rule not found." });

            var wsId = rule.WorkspaceId;
            _db.ApprovalRules.Remove(rule);
            await _db.SaveChangesAsync();

            var rest = await _db.ApprovalRules
                .Where(r => r.WorkspaceId == wsId)
                .OrderBy(r => r.Priority)
                .ThenBy(r => r.Id)
                .ToListAsync();
            for (var i = 0; i < rest.Count; i++) rest[i].Priority = i + 1;
            await _db.SaveChangesAsync();

            return Ok(new { deleted = id });
        }

        public record MoveDto(string? Direction);

        [HttpPost("rules/{id:int}/move")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> MoveRule(int id, [FromBody] MoveDto dto)
        {
            var rule = await _db.ApprovalRules.FirstOrDefaultAsync(r => r.Id == id);
            if (rule == null || !FvAuth.CanAccessWorkspace(Me, rule.WorkspaceId))
                return NotFound(new { message = "Rule not found." });

            var list = await _db.ApprovalRules
                .Where(r => r.WorkspaceId == rule.WorkspaceId)
                .OrderBy(r => r.Priority)
                .ThenBy(r => r.Id)
                .ToListAsync();

            var i = list.FindIndex(r => r.Id == id);
            var j = i;
            if (string.Equals(dto.Direction, "up", StringComparison.OrdinalIgnoreCase)) j = i - 1;
            else if (string.Equals(dto.Direction, "down", StringComparison.OrdinalIgnoreCase)) j = i + 1;

            if (j >= 0 && j < list.Count && j != i)
            {
                var moved = list[i];
                list[i] = list[j];
                list[j] = moved;
            }
            for (var k = 0; k < list.Count; k++) list[k].Priority = k + 1;
            await _db.SaveChangesAsync();

            return Ok(new { rules = list.Select(r => Shape(r)).ToList() });
        }

        // ------------------------------------------------------------------
        // Preview: "which route will this new request get?" (shown on the New Work Request form)
        // ------------------------------------------------------------------
        public record PreviewDto(
            int? WorkspaceId,
            string? Channel,
            decimal? Budget,
            string? SupplierName,
            string? Title,
            string? Brief,
            int DueInDays);

        [HttpPost("preview")]
        [FvAuthorize(FvRoles.SiteAdmin, FvRoles.BrandLead, FvRoles.MarketingOps)]
        public async Task<IActionResult> Preview([FromBody] PreviewDto dto)
        {
            var wsId = ScopeWorkspace(dto.WorkspaceId);
            var rules = await _db.ApprovalRules
                .AsNoTracking()
                .Where(r => r.WorkspaceId == wsId && r.IsActive)
                .ToListAsync();

            var input = new FvApproval.RuleInput(
                dto.Channel,
                dto.Budget,
                dto.SupplierName,
                (dto.Title ?? string.Empty) + " " + (dto.Brief ?? string.Empty),
                dto.DueInDays);

            var rule = FvApproval.Match(rules, input);
            if (rule == null)
                return Ok(new { matched = false, ruleName = string.Empty, steps = Array.Empty<string>(), stepLabels = Array.Empty<string>() });

            var steps = FvApproval.Split(rule.Steps);
            return Ok(new
            {
                matched = true,
                ruleId = rule.Id,
                ruleName = rule.Name,
                steps,
                stepLabels = steps.Select(s => FvApproval.Label(s)).ToArray()
            });
        }
    }
}
