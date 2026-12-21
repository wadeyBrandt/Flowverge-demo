using System;
using System.Collections.Generic;
using System.Globalization;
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
    [Route("api/v1/campaigns")]
    // Suppliers never see campaigns. Stricter rules are added on individual actions.
    [FvAuthorize(FvRoles.MarketingOps, FvRoles.BrandLead, FvRoles.Executive, FvRoles.SiteAdmin)]
    public class CampaignController : ControllerBase
    {
        private readonly FlowvergeDbContext _db;

        private static readonly string[] Statuses = { "Planning", "Active", "OnHold", "Completed" };

        public CampaignController(FlowvergeDbContext db)
        {
            _db = db;
        }

        private FvUser Me => FvAuth.Current(HttpContext)!;

        // ------------------------------------------------------------------
        // Everything the Campaigns screen needs in one call
        // ------------------------------------------------------------------
        [HttpGet("")]
        public async Task<IActionResult> GetAll([FromQuery] int workspaceId = 1)
        {
            var me = Me;
            var wsId = me.Role == FvRoles.SiteAdmin ? workspaceId : me.WorkspaceId;

            var campaigns = (await _db.Campaigns
                    .AsNoTracking()
                    .Where(c => c.WorkspaceId == wsId)
                    .ToListAsync())
                .OrderBy(c => c.LaunchDate ?? DateTime.MaxValue)
                .ThenBy(c => c.Name)
                .ToList();

            var items = await _db.WorkItems
                .AsNoTracking()
                .Where(w => w.WorkspaceId == wsId)
                .ToListAsync();
            var itemIds = new HashSet<int>(items.Select(i => i.Id));

            var campaignIds = campaigns.Select(c => c.Id).ToList();
            var links = new List<CampaignItem>();
            if (campaignIds.Count > 0)
            {
                links = (await _db.CampaignItems
                        .AsNoTracking()
                        .Where(l => campaignIds.Contains(l.CampaignId))
                        .ToListAsync())
                    .Where(l => itemIds.Contains(l.WorkItemId))
                    .ToList();
            }

            // Completion time and revision counts come from the Activity Log.
            // The last stage move or supplier status update on a delivered item is treated as its delivery time.
            var logs = await _db.ActivityLogs
                .AsNoTracking()
                .Where(l => l.WorkspaceId == wsId
                            && l.ReferenceCode != null
                            && (l.ActionType == "StageMoved" || l.ActionType == "SupplierUpdate" || l.ActionType == "ChangesRequested"))
                .Select(l => new { l.ReferenceCode, l.ActionType, l.Timestamp })
                .ToListAsync();
            var logsByCode = logs
                .GroupBy(l => l.ReferenceCode)
                .ToDictionary(g => g.Key, g => g.ToList());

            var rounds = await _db.ProofRounds
                .AsNoTracking()
                .Where(r => r.WorkspaceId == wsId)
                .ToListAsync();
            var roundsByItem = rounds
                .GroupBy(r => r.WorkItemId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.VersionNumber).ToList());

            var openByRound = (await _db.ProofComments
                    .AsNoTracking()
                    .Where(c => c.WorkspaceId == wsId && c.ParentCommentId == null && !c.IsResolved)
                    .ToListAsync())
                .GroupBy(c => c.ProofRoundId)
                .ToDictionary(g => g.Key, g => g.Count());

            var facts = new List<object>();
            foreach (var item in items)
            {
                DateTime? completedAt = null;
                var changeRequests = 0;
                if (item.ReferenceCode != null && logsByCode.TryGetValue(item.ReferenceCode, out var itemLogs))
                {
                    changeRequests = itemLogs.Count(l => l.ActionType == "ChangesRequested");
                    if (item.Stage == "Completed")
                    {
                        var moves = itemLogs.Where(l => l.ActionType != "ChangesRequested").ToList();
                        if (moves.Count > 0) completedAt = moves.Max(l => l.Timestamp);
                    }
                }

                var proofRounds = 0;
                var openComments = 0;
                string? proofStatus = null;
                if (roundsByItem.TryGetValue(item.Id, out var itemRounds) && itemRounds.Count > 0)
                {
                    proofRounds = itemRounds.Count;
                    proofStatus = itemRounds[0].Status;
                    openByRound.TryGetValue(itemRounds[0].Id, out openComments);
                }

                if (completedAt != null || changeRequests > 0 || proofRounds > 0)
                {
                    facts.Add(new
                    {
                        workItemId = item.Id,
                        completedAt,
                        changeRequests,
                        proofRounds,
                        openComments,
                        proofStatus
                    });
                }
            }

            return Ok(new
            {
                campaigns,
                links = links.Select(l => new { l.WorkItemId, l.CampaignId }),
                facts
            });
        }

        // ------------------------------------------------------------------
        // Create / edit / delete
        // ------------------------------------------------------------------
        public record CampaignDto(string? Name, string? Goal, string? Status, string? StartDate, string? LaunchDate, int? WorkspaceId);

        [HttpPost("")]
        public async Task<IActionResult> Create([FromBody] CampaignDto dto)
        {
            var me = Me;
            var wsId = me.WorkspaceId;
            if (me.Role == FvRoles.SiteAdmin && dto.WorkspaceId.HasValue && dto.WorkspaceId.Value > 0)
                wsId = dto.WorkspaceId.Value;
            if (!await _db.Workspaces.AnyAsync(w => w.Id == wsId))
                return BadRequest(new { message = "That organisation does not exist." });

            var error = ValidateDto(dto, out var name, out var goal, out var status, out var start, out var launch);
            if (error != null) return BadRequest(new { message = error });

            var lowered = name.ToLower();
            if (await _db.Campaigns.AnyAsync(c => c.WorkspaceId == wsId && c.Name.ToLower() == lowered))
                return BadRequest(new { message = "A campaign with this name already exists." });

            var campaign = new Campaign
            {
                WorkspaceId = wsId,
                Name = name,
                Goal = goal,
                Status = status,
                StartDate = start,
                LaunchDate = launch,
                CreatedBy = FvAuth.ShortName(me.FullName),
                CreatedAt = DateTime.UtcNow
            };
            _db.Campaigns.Add(campaign);
            await _db.SaveChangesAsync();
            return Ok(campaign);
        }

        [HttpPut("{id:int}")]
        public async Task<IActionResult> Update(int id, [FromBody] CampaignDto dto)
        {
            var me = Me;
            var campaign = await _db.Campaigns.FirstOrDefaultAsync(c => c.Id == id);
            if (campaign == null || !FvAuth.CanAccessWorkspace(me, campaign.WorkspaceId))
                return NotFound(new { message = "Campaign not found." });

            var error = ValidateDto(dto, out var name, out var goal, out var status, out var start, out var launch);
            if (error != null) return BadRequest(new { message = error });

            var lowered = name.ToLower();
            if (await _db.Campaigns.AnyAsync(c => c.WorkspaceId == campaign.WorkspaceId && c.Id != id && c.Name.ToLower() == lowered))
                return BadRequest(new { message = "A campaign with this name already exists." });

            campaign.Name = name;
            campaign.Goal = goal;
            campaign.Status = status;
            campaign.StartDate = start;
            campaign.LaunchDate = launch;
            await _db.SaveChangesAsync();
            return Ok(campaign);
        }

        // Deleting a campaign never deletes deliverables, it only unlinks them.
        [HttpDelete("{id:int}")]
        [FvAuthorize(FvRoles.BrandLead, FvRoles.Executive, FvRoles.SiteAdmin)]
        public async Task<IActionResult> Delete(int id)
        {
            var me = Me;
            var campaign = await _db.Campaigns.FirstOrDefaultAsync(c => c.Id == id);
            if (campaign == null || !FvAuth.CanAccessWorkspace(me, campaign.WorkspaceId))
                return NotFound(new { message = "Campaign not found." });

            var links = await _db.CampaignItems.Where(l => l.CampaignId == id).ToListAsync();
            _db.CampaignItems.RemoveRange(links);
            await BudgetController.ForgetCampaignAsync(_db, id);
            _db.Campaigns.Remove(campaign);
            await _db.SaveChangesAsync();
            return Ok(new { deleted = id, unlinked = links.Count });
        }

        // ------------------------------------------------------------------
        // Put a deliverable in a campaign (or take it out with campaignId = null)
        // ------------------------------------------------------------------
        public record AssignDto(int? CampaignId);

        [HttpPost("items/{itemId:int}/assign")]
        [FvAuthorize(FvRoles.MarketingOps, FvRoles.BrandLead, FvRoles.SiteAdmin)]
        public async Task<IActionResult> Assign(int itemId, [FromBody] AssignDto dto)
        {
            var me = Me;
            var item = await _db.WorkItems.FirstOrDefaultAsync(w => w.Id == itemId);
            if (item == null || !FvAuth.CanAccessWorkspace(me, item.WorkspaceId))
                return NotFound(new { message = "Deliverable not found." });

            var existing = await _db.CampaignItems.FirstOrDefaultAsync(l => l.WorkItemId == itemId);

            if (!dto.CampaignId.HasValue || dto.CampaignId.Value <= 0)
            {
                if (existing != null)
                {
                    _db.CampaignItems.Remove(existing);
                    await _db.SaveChangesAsync();
                }
                return Ok(new { workItemId = itemId, campaignId = (int?)null });
            }

            var campaign = await _db.Campaigns.FirstOrDefaultAsync(c => c.Id == dto.CampaignId.Value);
            if (campaign == null || campaign.WorkspaceId != item.WorkspaceId)
                return BadRequest(new { message = "Choose a campaign from the same organisation." });

            if (existing == null)
                _db.CampaignItems.Add(new CampaignItem { CampaignId = campaign.Id, WorkItemId = itemId });
            else
                existing.CampaignId = campaign.Id;

            await _db.SaveChangesAsync();
            return Ok(new { workItemId = itemId, campaignId = (int?)campaign.Id });
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------
        private static string? ValidateDto(
            CampaignDto dto,
            out string name,
            out string goal,
            out string status,
            out DateTime? start,
            out DateTime? launch)
        {
            name = FvAuth.Clip(dto.Name, 120);
            goal = FvAuth.Clip(dto.Goal, 600);
            status = (dto.Status ?? "Planning").Trim();
            start = null;
            launch = null;

            if (name.Length == 0) return "Give the campaign a name.";
            if (!Statuses.Contains(status)) return "Unknown campaign status.";
            if (!TryParseDay(dto.StartDate, out start)) return "The start date is not valid.";
            if (!TryParseDay(dto.LaunchDate, out launch)) return "The launch date is not valid.";
            if (start.HasValue && launch.HasValue && launch.Value < start.Value)
                return "The launch date must be on or after the start date.";
            return null;
        }

        // Accepts "yyyy-MM-dd" (or a longer ISO text, of which the first 10 characters are used)
        // and stores it as that calendar day at 00:00 UTC. Blank means "no date".
        private static bool TryParseDay(string? text, out DateTime? value)
        {
            value = null;
            var t = (text ?? string.Empty).Trim();
            if (t.Length == 0) return true;
            if (t.Length > 10) t = t.Substring(0, 10);

            if (DateTime.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                value = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Utc);
                return true;
            }
            return false;
        }
    }
}
