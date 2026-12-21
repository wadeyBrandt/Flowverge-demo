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
    [Route("api/v1/workflow")]
    [FvAuthorize] // every endpoint needs a signed-in user; stricter role rules are on each action
    public class WorkflowController : ControllerBase
    {
        private readonly FlowvergeDbContext _db;

        private static readonly string[] KnownStages = { "Intake", "Approval", "Production", "SupplierDelivery", "Completed" };
        private static readonly string[] KnownHealth = { "OnTrack", "NeedsApproval", "AtRisk" };

        // The only stage moves the page offers. Leaving "Approval" is done through the review endpoint,
        // so every approval gets the self-approval check and an audit entry.
        private static readonly Dictionary<string, string> AllowedMoves = new Dictionary<string, string>
        {
            { "Intake", "Approval" },
            { "Production", "SupplierDelivery" },
            { "SupplierDelivery", "Completed" }
        };

        public WorkflowController(FlowvergeDbContext db)
        {
            _db = db;
        }

        private FvUser Me => FvAuth.Current(HttpContext)!;

        // ------------------------------------------------------------------
        // Dashboard
        // ------------------------------------------------------------------
        [HttpGet("dashboard")]
        public async Task<IActionResult> GetDashboard([FromQuery] int workspaceId = 1)
        {
            var me = Me;
            var isAdmin = me.Role == FvRoles.SiteAdmin;

            var allWorkspaces = await _db.Workspaces.AsNoTracking().OrderBy(w => w.Id).ToListAsync();
            // Only a Site Admin may see other organisations
            var visibleWorkspaces = isAdmin
                ? allWorkspaces
                : allWorkspaces.Where(w => w.Id == me.WorkspaceId).ToList();

            var requestedId = isAdmin ? workspaceId : me.WorkspaceId;
            var workspace = visibleWorkspaces.FirstOrDefault(w => w.Id == requestedId) ?? visibleWorkspaces.FirstOrDefault();
            var activeId = workspace?.Id ?? me.WorkspaceId;

            var items = await _db.WorkItems
                .AsNoTracking()
                .Where(w => w.WorkspaceId == activeId && w.Stage != "Withdrawn")
                .OrderBy(w => w.DueDate)
                .ToListAsync();

            // A supplier only ever receives their own deliverables
            if (me.Role == FvRoles.Supplier)
                items = items.Where(i => FvAuth.SupplierMatches(me, i.SupplierName)).ToList();

            var assets = await _db.BrandAssets
                .AsNoTracking()
                .Where(a => a.WorkspaceId == activeId)
                .ToListAsync();

            var logs = await _db.ActivityLogs
                .AsNoTracking()
                .Where(l => l.WorkspaceId == activeId)
                .OrderByDescending(l => l.Timestamp)
                .Take(25)
                .ToListAsync();

            if (me.Role == FvRoles.Supplier)
            {
                var codes = new HashSet<string>(items.Select(i => i.ReferenceCode));
                logs = logs.Where(l => codes.Contains(l.ReferenceCode)).ToList();
            }

            var categories = await _db.WorkspaceCategories
                .AsNoTracking()
                .Where(c => c.WorkspaceId == activeId)
                .OrderBy(c => c.Id)
                .ToListAsync();

            // Approval routes and budgets. Suppliers never see these. If the approval tables are not ready yet
            // (for example in the first seconds after a deploy), the dashboard still loads without them.
            object approvals = Array.Empty<object>();
            if (me.Role != FvRoles.Supplier)
            {
                try
                {
                    var ids = items.Select(i => i.Id).ToList();
                    if (ids.Count > 0)
                    {
                        var plans = await _db.ApprovalPlans
                            .AsNoTracking()
                            .Where(p => ids.Contains(p.WorkItemId))
                            .ToListAsync();
                        var decisions = await _db.ApprovalDecisions
                            .AsNoTracking()
                            .Where(d => ids.Contains(d.WorkItemId))
                            .OrderBy(d => d.DecidedAt)
                            .ToListAsync();

                        approvals = plans.Select(p => new
                        {
                            workItemId = p.WorkItemId,
                            budget = FvBudget.CanSeeAmounts(me, items.FirstOrDefault(i => i.Id == p.WorkItemId)) ? p.Budget : null,
                            ruleName = p.RuleName,
                            steps = FvApproval.Split(p.Steps),
                            currentStep = p.CurrentStep,
                            status = p.Status,
                            decisions = decisions
                                .Where(d => d.WorkItemId == p.WorkItemId)
                                .Select(d => new
                                {
                                    stepIndex = d.StepIndex,
                                    role = d.StepRole,
                                    decidedBy = d.DecidedBy,
                                    decidedByRole = d.DecidedByRole,
                                    decidedAt = d.DecidedAt
                                })
                                .ToList()
                        }).ToList();
                    }
                }
                catch
                {
                    approvals = Array.Empty<object>();
                }
            }

            var summary = new
            {
                totalActive = items.Count(i => i.Stage != "Completed"),
                onTrack = items.Count(i => i.HealthStatus == "OnTrack" && i.Stage != "Completed"),
                needsApproval = items.Count(i => i.Stage == "Approval" || i.HealthStatus == "NeedsApproval"),
                atRisk = items.Count(i => i.HealthStatus == "AtRisk" && i.Stage != "Completed"),
                hoursSavedWeekly = Math.Round(items.Count * 1.4, 1)
            };

            return Ok(new { workspaces = visibleWorkspaces, workspace, summary, items, assets, logs, categories, approvals });
        }

        // ------------------------------------------------------------------
        // Create a request: Marketing Ops, Brand Lead, Site Admin
        // The request gets its approval route now, from the rules that exist at this moment.
        // ------------------------------------------------------------------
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
            string? ActorRole,
            decimal? Budget);

        [HttpPost("items")]
        [FvAuthorize(FvRoles.MarketingOps, FvRoles.BrandLead, FvRoles.SiteAdmin)]
        public async Task<IActionResult> CreateWorkItem([FromBody] CreateWorkItemDto dto)
        {
            var me = Me;
            var title = FvAuth.Clip(dto.Title, 200);
            if (title.Length == 0)
                return BadRequest(new { message = "Campaign or deliverable title is required." });

            decimal? budget = null;
            if (dto.Budget.HasValue)
            {
                if (dto.Budget.Value < 0 || dto.Budget.Value > 1_000_000_000m)
                    return BadRequest(new { message = "The budget must be between R0 and R1 000 000 000." });
                budget = Math.Round(dto.Budget.Value, 2);
            }

            // Everyone except a Site Admin creates work in their own organisation only
            var wsId = me.WorkspaceId;
            if (me.Role == FvRoles.SiteAdmin && dto.WorkspaceId > 0) wsId = dto.WorkspaceId;
            if (!await _db.Workspaces.AnyAsync(w => w.Id == wsId))
                return BadRequest(new { message = "That organisation does not exist." });

            var refCode = await FvRefCodes.NextAsync(_db);
            var supplier = FvAuth.Clip(dto.SupplierName, 100);
            var channel = FvAuth.Clip(dto.Channel, 100);
            var owner = FvAuth.Clip(dto.OwnerName, 100);
            var approver = FvAuth.Clip(dto.ApproverRole, 40);
            var dueDays = dto.DueInDays > 0 ? Math.Min(dto.DueInDays, 365) : 5;

            var item = new WorkItem
            {
                WorkspaceId = wsId,
                ReferenceCode = refCode,
                Title = title,
                Channel = channel.Length == 0 ? "Campaign" : channel,
                BriefSummary = FvAuth.Clip(dto.BriefSummary, 2000),
                Stage = "Intake",
                HealthStatus = "OnTrack",
                OwnerName = owner.Length == 0 ? "Marketing Team" : owner,
                ApproverRole = approver.Length == 0 ? "Brand Lead" : approver,
                SupplierName = supplier.Length == 0 ? "Internal Team" : supplier,
                SupplierDeliverableStatus = supplier.Length == 0 ? "Not Required" : "Awaiting Quote",
                DueDate = DateTime.UtcNow.AddDays(dueDays)
            };
            _db.WorkItems.Add(item);
            await _db.SaveChangesAsync();   // gives the request its Id

            try
            {
                var rules = await _db.ApprovalRules
                    .AsNoTracking()
                    .Where(r => r.WorkspaceId == wsId && r.IsActive)
                    .ToListAsync();

                var rule = FvApproval.Match(rules, new FvApproval.RuleInput(
                    item.Channel, budget, item.SupplierName, item.Title + " " + item.BriefSummary, dueDays));

                _db.ApprovalPlans.Add(new ApprovalPlan
                {
                    WorkItemId = item.Id,
                    WorkspaceId = wsId,
                    Budget = budget,
                    RuleId = rule?.Id,
                    RuleName = rule?.Name ?? string.Empty,
                    Steps = rule?.Steps ?? string.Empty,
                    CurrentStep = 0,
                    Status = "Pending",
                    CreatedAt = DateTime.UtcNow
                });

                var route = string.Empty;
                if (rule != null)
                {
                    var labels = FvApproval.Split(rule.Steps).Select(s => FvApproval.Label(s)).ToArray();
                    route = ". Approval route: " + string.Join(" → ", labels) + " (rule: " + rule.Name + ")";
                }

                _db.ActivityLogs.Add(new ActivityLog
                {
                    WorkspaceId = wsId,
                    ReferenceCode = refCode,
                    ActionType = "Created",
                    Description = $"Created new request: '{item.Title}' ({item.Channel}){route}",
                    ActorName = FvAuth.ShortName(me.FullName),
                    ActorRole = FvAuth.ActorLabel(me, dto.ActorRole),
                    Timestamp = DateTime.UtcNow
                });

                await _db.SaveChangesAsync();
            }
            catch
            {
                // Never leave a request behind without its approval route
                _db.ChangeTracker.Clear();
                var orphan = await _db.WorkItems.FindAsync(item.Id);
                if (orphan != null)
                {
                    _db.WorkItems.Remove(orphan);
                    await _db.SaveChangesAsync();
                }
                return StatusCode(500, new { message = "The request could not be saved. Please try again." });
            }

            return Ok(item);
        }

        // ------------------------------------------------------------------
        // Approve / request changes: Brand Lead, CMO, Legal, Site Admin
        //   * With no approval rule on the request, a Brand Lead or CMO approves (as before).
        //   * With a rule, each step must be approved by the person in that role, in order,
        //     and a different person must approve each step. Site Admin can act for any step.
        //   * Legal can only review work a rule routes to them.
        // ------------------------------------------------------------------
        public record ReviewActionDto(bool Approved, bool BrandChecklistPassed, string? Notes, string? ActorName, string? ActorRole);

        [HttpPost("items/{id}/review")]
        [FvAuthorize(FvRoles.BrandLead, FvRoles.Executive, FvApproval.LegalRole, FvRoles.SiteAdmin)]
        public async Task<IActionResult> ReviewItem(int id, [FromBody] ReviewActionDto dto)
        {
            var me = Me;
            var item = await _db.WorkItems.FindAsync(id);
            if (item == null || !FvAuth.CanAccessWorkspace(me, item.WorkspaceId))
                return NotFound(new { message = "Deliverable not found." });

            if (item.Stage != "Approval")
                return Conflict(new { message = "This deliverable is not waiting for approval." });

            // Separation of duties, checked against the signed-in person, not what the page says
            if (me.Role != FvRoles.SiteAdmin && FvAuth.SameName(item.OwnerName, me.FullName))
            {
                return BadRequest(new { message = "Self-approval blocked: a different Brand Lead or Executive must approve this deliverable." });
            }

            var plan = await _db.ApprovalPlans.FirstOrDefaultAsync(p => p.WorkItemId == item.Id);
            var steps = plan == null ? Array.Empty<string>() : FvApproval.Split(plan.Steps);
            var routed = plan != null && steps.Length > 0 && plan.CurrentStep >= 0 && plan.CurrentStep < steps.Length;
            var stepRole = routed ? steps[plan!.CurrentStep] : string.Empty;

            if (routed)
            {
                if (me.Role != FvRoles.SiteAdmin && me.Role != stepRole)
                {
                    return StatusCode(403, new
                    {
                        message = $"This request is waiting for {FvApproval.Label(stepRole)} (step {plan!.CurrentStep + 1} of {steps.Length})."
                    });
                }

                if (dto.Approved && me.Role != FvRoles.SiteAdmin &&
                    await _db.ApprovalDecisions.AnyAsync(d => d.WorkItemId == item.Id && d.DecidedByUserId == me.Id))
                {
                    return BadRequest(new { message = "You already approved an earlier step on this request. A different person must approve this step." });
                }
            }
            else if (me.Role == FvApproval.LegalRole)
            {
                return StatusCode(403, new { message = "Legal / Compliance can only review work that an approval rule routes to them." });
            }

            var stepNumber = routed ? plan!.CurrentStep + 1 : 0;
            var stepLabel = routed ? FvApproval.Label(stepRole) : string.Empty;
            var note = FvAuth.Clip(dto.Notes, 500);
            var actorName = FvAuth.ShortName(me.FullName);
            var actorLabel = FvAuth.ActorLabel(me, dto.ActorRole);

            // The brand-check note is written by the Brand Lead step (or by the first step when no Brand Lead is
            // in the route). Later steps keep it, and a rejection always records its reason.
            var updateBrandFields = !dto.Approved
                || !routed
                || stepRole == FvRoles.BrandLead
                || (!steps.Contains(FvRoles.BrandLead) && plan!.CurrentStep == 0);
            if (updateBrandFields)
            {
                item.BrandChecklistPassed = dto.BrandChecklistPassed;
                item.ApprovalNotes = note;
            }

            string description;
            if (dto.Approved)
            {
                if (routed)
                {
                    _db.ApprovalDecisions.Add(new ApprovalDecision
                    {
                        WorkItemId = item.Id,
                        StepIndex = plan!.CurrentStep,
                        StepRole = stepRole,
                        DecidedBy = actorName,
                        DecidedByUserId = me.Id,
                        DecidedByRole = actorLabel,
                        Note = note,
                        DecidedAt = DateTime.UtcNow
                    });
                    plan.CurrentStep++;
                }

                if (routed && plan!.CurrentStep < steps.Length)
                {
                    // More approvals are still needed: the request stays in Brand Approval
                    description = $"Approved step {stepNumber} of {steps.Length} ({stepLabel}) for '{item.Title}' → waiting for {FvApproval.Label(steps[plan.CurrentStep])}";
                }
                else
                {
                    item.Stage = string.IsNullOrWhiteSpace(item.SupplierName) || item.SupplierName == "Internal Team"
                        ? "Production"
                        : "SupplierDelivery";
                    item.HealthStatus = "OnTrack";
                    if (item.Stage == "SupplierDelivery")
                        item.SupplierDeliverableStatus = "Approved & In Production";

                    if (routed) plan!.Status = "Approved";

                    description = routed
                        ? $"Approved final step {stepNumber} of {steps.Length} ({stepLabel}) for '{item.Title}' → moved to {item.Stage}"
                        : $"Approved brand compliance for '{item.Title}' → moved to {item.Stage}";
                }
            }
            else
            {
                item.Stage = "Production";
                item.HealthStatus = "AtRisk";
                if (routed) plan!.Status = "ChangesRequested";

                description = routed
                    ? $"Requested revisions on '{item.Title}' at step {stepNumber} of {steps.Length} ({stepLabel}) → returned to Production"
                    : $"Requested revisions on '{item.Title}' → returned to Production";
            }

            _db.ActivityLogs.Add(new ActivityLog
            {
                WorkspaceId = item.WorkspaceId,
                ReferenceCode = item.ReferenceCode,
                ActionType = dto.Approved ? "Approved" : "ChangesRequested",
                Description = description,
                ActorName = actorName,
                ActorRole = actorLabel,
                Timestamp = DateTime.UtcNow
            });

            await _db.SaveChangesAsync();
            return Ok(item);
        }

        // ------------------------------------------------------------------
        // Move work / update supplier status
        //   Marketing Ops, Brand Lead, Site Admin : the allowed stage moves + status
        //   Supplier                              : delivery status on their own items only
        //   Executive, Legal                      : read and approve only
        // ------------------------------------------------------------------
        public record AdvanceStageDto(string? Stage, string? SupplierDeliverableStatus, string? HealthStatus, string? ActorName, string? ActorRole);

        [HttpPatch("items/{id}/stage")]
        public async Task<IActionResult> UpdateStage(int id, [FromBody] AdvanceStageDto dto)
        {
            var me = Me;
            var item = await _db.WorkItems.FindAsync(id);
            if (item == null || !FvAuth.CanSeeItem(me, item))
                return NotFound(new { message = "Deliverable not found." });
            if (item.Stage == "Withdrawn")
                return Conflict(new { message = "This request has been withdrawn." });

            var newStage = (dto.Stage ?? string.Empty).Trim();
            var newHealth = (dto.HealthStatus ?? string.Empty).Trim();
            var newSupplierStatus = (dto.SupplierDeliverableStatus ?? string.Empty).Trim();
            if (newSupplierStatus.Length > 60)
                return BadRequest(new { message = "That supplier status is too long." });

            if (me.Role == FvRoles.Supplier)
            {
                if (newSupplierStatus.Length == 0)
                    return StatusCode(403, new { message = "Suppliers can only update their delivery status." });

                // The supplier screen also sends a stage and health. Those belong to the internal
                // team, so they are ignored here rather than rejected.
                newStage = string.Empty;
                newHealth = string.Empty;
            }
            else
            {
                if (me.Role == FvRoles.Executive || me.Role == FvApproval.LegalRole)
                    return StatusCode(403, new { message = "Your role can approve work but cannot move it between stages." });

                if (newHealth.Length > 0 && !KnownHealth.Contains(newHealth))
                    return BadRequest(new { message = "Unknown health status." });

                if (newStage.Length > 0 && newStage != item.Stage)
                {
                    if (!KnownStages.Contains(newStage))
                        return BadRequest(new { message = "Unknown stage." });

                    if (!AllowedMoves.TryGetValue(item.Stage, out var allowedNext) || allowedNext != newStage)
                    {
                        return Conflict(new
                        {
                            message = item.Stage == "Approval"
                                ? "Work in approval can only be moved by approving it or requesting changes."
                                : $"This deliverable cannot move from {item.Stage} to {newStage}."
                        });
                    }
                }
            }

            if (newStage.Length > 0 && newStage != item.Stage)
            {
                item.Stage = newStage;
                if (newStage == "Approval" && newHealth.Length == 0) item.HealthStatus = "NeedsApproval";
            }
            if (newHealth.Length > 0) item.HealthStatus = newHealth;
            if (newSupplierStatus.Length > 0) item.SupplierDeliverableStatus = newSupplierStatus;

            var isVendorUpdate = newSupplierStatus.Length > 0;
            _db.ActivityLogs.Add(new ActivityLog
            {
                WorkspaceId = item.WorkspaceId,
                ReferenceCode = item.ReferenceCode,
                ActionType = isVendorUpdate ? "SupplierUpdate" : "StageMoved",
                Description = isVendorUpdate
                    ? $"Updated supplier status on '{item.Title}' to '{newSupplierStatus}'"
                    : $"Moved '{item.Title}' to stage: {item.Stage}",
                ActorName = FvAuth.ShortName(me.FullName),
                ActorRole = FvAuth.ActorLabel(me, dto.ActorRole),
                Timestamp = DateTime.UtcNow
            });

            await _db.SaveChangesAsync();
            return Ok(item);
        }

        // ------------------------------------------------------------------
        // Diagnostic assessment (the original endpoint, kept as a fallback for the older page)
        //   Site Admin : can set up a new organisation (as before)
        //   Everyone else (not suppliers): updates their own organisation only
        // ------------------------------------------------------------------
        public record AssessmentSubmitDto(string CompanyName, string Industry, string Role, string[] FlaggedStages);

        [HttpPost("assessment")]
        [FvAuthorize(FvRoles.BrandLead, FvRoles.Executive, FvRoles.MarketingOps, FvRoles.SiteAdmin)]
        public async Task<IActionResult> ApplyAssessment([FromBody] AssessmentSubmitDto dto)
        {
            var me = Me;
            var flagged = (dto.FlaggedStages ?? Array.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => FvAuth.Clip(s, 80))
                .Take(10)
                .ToArray();

            var snapshot = flagged.Length == 0
                ? "0 of 5 areas flagged: High operational readiness across all stages"
                : $"{flagged.Length} of 5 areas flagged: {string.Join(", ", flagged)}";

            var industry = FvAuth.Clip(dto.Industry, 100);
            var respondent = FvAuth.Clip(dto.Role, 60);
            if (respondent.Length == 0) respondent = me.RoleLabel;

            Workspace? ws;
            if (me.Role == FvRoles.SiteAdmin)
            {
                var name = FvAuth.Clip(dto.CompanyName, 120);
                if (name.Length == 0) name = "New Client Brand";

                ws = await _db.Workspaces.FirstOrDefaultAsync(w => w.CompanyName.ToLower() == name.ToLower());
                if (ws == null)
                {
                    ws = new Workspace
                    {
                        CompanyName = name,
                        Industry = industry.Length == 0 ? "Brand & Marketing" : industry,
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
                    ws.Industry = industry.Length == 0 ? ws.Industry : industry;
                    ws.FrictionSnapshot = snapshot;
                }
            }
            else
            {
                ws = await _db.Workspaces.FirstOrDefaultAsync(w => w.Id == me.WorkspaceId);
                if (ws == null) return NotFound(new { message = "Your organisation could not be found." });
                ws.Industry = industry.Length == 0 ? ws.Industry : industry;
                ws.FrictionSnapshot = snapshot;
            }

            var refCode = await FvRefCodes.NextAsync(_db);
            var topBottleneck = flagged.FirstOrDefault() ?? "Campaign Launch";

            _db.WorkItems.Add(new WorkItem
            {
                WorkspaceId = ws.Id,
                ReferenceCode = refCode,
                Title = $"{ws.CompanyName} — {topBottleneck} Workflow Setup",
                Channel = "Brand Operations",
                BriefSummary = $"Auto-generated from {respondent} diagnostic assessment to resolve '{topBottleneck}' bottlenecks.",
                Stage = flagged.Contains("Getting work approved") ? "Approval" : "Intake",
                HealthStatus = flagged.Contains("Getting work approved") ? "NeedsApproval" : "OnTrack",
                OwnerName = respondent,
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
                ActorName = FvAuth.ShortName(me.FullName),
                ActorRole = me.RoleLabel,
                Timestamp = DateTime.UtcNow
            });

            await _db.SaveChangesAsync();
            return Ok(ws);
        }

        // ------------------------------------------------------------------
        // Site Admin only: users and organisations
        // ------------------------------------------------------------------
        public record CreateUserAdminDto(
            int WorkspaceId,
            string FullName,
            string Email,
            string Password,
            string Role);

        [HttpPost("admin/users")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> CreateUserAdmin([FromBody] CreateUserAdminDto dto)
        {
            var fullName = FvAuth.Clip(dto.FullName, 120);
            var cleanEmail = FvAuth.Clip(dto.Email, 200).ToLower();
            if (dto.WorkspaceId <= 0 || fullName.Length == 0 || cleanEmail.Length == 0)
                return BadRequest(new { message = "Organization, full name, and email are required." });
            if (!cleanEmail.Contains('@'))
                return BadRequest(new { message = "Please enter a valid email address." });
            if (!string.IsNullOrWhiteSpace(dto.Password) && dto.Password.Length < 8)
                return BadRequest(new { message = "The password must be at least 8 characters." });
            if (!await _db.Workspaces.AnyAsync(w => w.Id == dto.WorkspaceId))
                return BadRequest(new { message = "That organisation does not exist." });

            if (await _db.Users.AnyAsync(u => u.Email.ToLower() == cleanEmail))
                return BadRequest(new { message = "A user with this email already exists." });

            var roleLabels = new Dictionary<string, string>
            {
                ["BrandLead"] = "Brand Lead",
                ["Executive"] = "CMO / Executive",
                ["MarketingOps"] = "Marketing Ops & Dev",
                ["Supplier"] = "External Supplier",
                [FvApproval.LegalRole] = FvApproval.LegalLabel
            };

            var requestedRole = dto.Role ?? string.Empty;
            var rawPassword = string.IsNullOrWhiteSpace(dto.Password) ? "Flowverge123!" : dto.Password;
            var user = new AppUser
            {
                WorkspaceId = dto.WorkspaceId,
                FullName = fullName,
                Email = cleanEmail,
                PasswordHash = AuthController.HashPassword(rawPassword),
                Role = roleLabels.ContainsKey(requestedRole) ? requestedRole : "MarketingOps",
                RoleLabel = roleLabels.TryGetValue(requestedRole, out var lbl) ? lbl : "Marketing Ops & Dev"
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
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> CreateWorkspaceAdmin([FromBody] CreateWorkspaceAdminDto dto)
        {
            var company = FvAuth.Clip(dto.CompanyName, 120);
            if (company.Length == 0)
                return BadRequest(new { message = "Company name is required." });

            var adminEmail = FvAuth.Clip(dto.AdminEmail, 200).ToLower();
            if (adminEmail.Length > 0 && await _db.Users.AnyAsync(u => u.Email.ToLower() == adminEmail))
                return BadRequest(new { message = "A user with this email already exists." });

            var industry = FvAuth.Clip(dto.Industry, 100);
            var ws = new Workspace
            {
                CompanyName = company,
                Industry = industry.Length == 0 ? "Brand & Marketing" : industry,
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
                foreach (var raw in dto.CustomCategories.Split(',', StringSplitOptions.RemoveEmptyEntries).Take(20))
                {
                    var clean = FvAuth.Clip(raw, 100);
                    if (clean.Length > 0)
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

            if (adminEmail.Length > 0)
            {
                var adminName = FvAuth.Clip(dto.AdminName, 120);
                _db.Users.Add(new AppUser
                {
                    WorkspaceId = ws.Id,
                    FullName = adminName.Length == 0 ? "Brand Lead" : adminName,
                    Email = adminEmail,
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
