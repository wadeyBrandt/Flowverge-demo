using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Flowverge.Api.Data;
using Flowverge.Api.Models;
using Flowverge.Api.Security;

namespace Flowverge.Api.Services
{
    // Looks for due-date reminders, remembers which ones were sent, and queues one combined message
    // per person. NotifyService sends what is queued.
    public sealed class ReminderService
    {
        private const string BaselineKey = "remindersBaseline";

        private readonly FlowvergeDbContext _db;
        private readonly NotifyOptions _o;
        private readonly ILogger<ReminderService> _log;

        public ReminderService(FlowvergeDbContext db, NotifyOptions options, ILogger<ReminderService> log)
        {
            _db = db;
            _o = options;
            _log = log;
        }

        private sealed class Msg
        {
            public string Title = string.Empty;
            public string Short = string.Empty;
            public string Text = string.Empty;
            public string Html = string.Empty;
        }

        private static string Clip(string? s, int n)
        {
            var t = (s ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length > n ? t.Substring(0, n - 1) + "..." : t;
        }

        private string OpenUrl()
        {
            return string.IsNullOrEmpty(_o.BaseUrl) ? "/" : _o.BaseUrl + "/";
        }

        private static string Footer()
        {
            return "You are getting this because of your Flowverge notification settings. Due-date reminders can be switched off any time from the profile menu: Notification settings.";
        }

        // ------------------------------------------------------------------
        // Gathering what the rules need
        // ------------------------------------------------------------------
        private async Task<Dictionary<int, DateTime>> EnteredApprovalAsync(
            List<WorkItem> items, List<ApprovalPlan> plans, List<ApprovalDecision> decisions, CancellationToken ct)
        {
            var result = new Dictionary<int, DateTime>();
            var waiting = items.Where(i => i.Stage == "Approval").ToList();
            if (waiting.Count == 0) return result;

            var codes = waiting.Select(i => i.ReferenceCode).ToList();
            var logs = await _db.ActivityLogs.AsNoTracking()
                .Where(l => l.ActionType == "StageMoved" && codes.Contains(l.ReferenceCode))
                .Select(l => new { l.WorkspaceId, l.ReferenceCode, l.Description, l.Timestamp })
                .ToListAsync(ct);

            foreach (var item in waiting)
            {
                var plan = plans.FirstOrDefault(p => p.WorkItemId == item.Id);
                var steps = plan == null ? Array.Empty<string>() : FvApproval.Split(plan.Steps);
                var step = (plan != null && steps.Length > 0 && plan.CurrentStep > 0 && plan.CurrentStep < steps.Length) ? plan.CurrentStep : 0;

                // Later steps start when the step before was approved
                if (step > 0)
                {
                    var previous = decisions
                        .Where(d => d.WorkItemId == item.Id && d.StepIndex == step - 1)
                        .OrderByDescending(d => d.DecidedAt)
                        .FirstOrDefault();
                    if (previous != null)
                    {
                        result[item.Id] = previous.DecidedAt;
                        continue;
                    }
                }

                // Otherwise: the last time it was sent for approval
                var moved = logs
                    .Where(l => l.WorkspaceId == item.WorkspaceId && l.ReferenceCode == item.ReferenceCode
                                && l.Description != null && l.Description.EndsWith("stage: Approval", StringComparison.Ordinal))
                    .OrderByDescending(l => l.Timestamp)
                    .FirstOrDefault();
                if (moved != null)
                {
                    result[item.Id] = moved.Timestamp;
                    continue;
                }

                // Last resort: when the approvers were first told about it
                var waitPrefix = "wait:" + item.Id + ":";
                var queued = await _db.NotificationOutboxes.AsNoTracking()
                    .Where(o => o.Kind == "wait" && o.DedupeKey.StartsWith(waitPrefix))
                    .OrderBy(o => o.CreatedAt)
                    .Select(o => (DateTime?)o.CreatedAt)
                    .FirstOrDefaultAsync(ct);
                if (queued.HasValue) result[item.Id] = queued.Value;
            }
            return result;
        }

        private async Task<ReminderInput> LoadAsync(DateTime nowUtc, bool snapshot, CancellationToken ct)
        {
            var input = new ReminderInput { NowUtc = nowUtc, Snapshot = snapshot };
            input.Users = await _db.Users.AsNoTracking().ToListAsync(ct);
            input.Items = await _db.WorkItems.AsNoTracking()
                .Where(i => i.Stage != "Completed" && i.Stage != "Withdrawn")
                .ToListAsync(ct);

            var ids = input.Items.Select(i => i.Id).ToList();
            input.Plans = await _db.ApprovalPlans.AsNoTracking().Where(p => ids.Contains(p.WorkItemId)).ToListAsync(ct);
            input.Decisions = await _db.ApprovalDecisions.AsNoTracking().Where(d => ids.Contains(d.WorkItemId)).ToListAsync(ct);
            input.Campaigns = await _db.Campaigns.AsNoTracking().Where(c => c.Status != "Completed").ToListAsync(ct);
            var campaignIds = input.Campaigns.Select(c => c.Id).ToList();
            input.Links = await _db.CampaignItems.AsNoTracking().Where(l => campaignIds.Contains(l.CampaignId)).ToListAsync(ct);
            input.EnteredApproval = await EnteredApprovalAsync(input.Items, input.Plans, input.Decisions, ct);

            if (!snapshot)
            {
                var marks = await _db.ReminderMarks.AsNoTracking().Select(m => new { m.UserId, m.EventKey }).ToListAsync(ct);
                foreach (var m in marks) input.Seen.Add(m.UserId + "|" + m.EventKey);
            }
            return input;
        }

        // ------------------------------------------------------------------
        // Writing the message
        // ------------------------------------------------------------------
        private static string SummaryOf(List<ReminderEvent> events)
        {
            var parts = new List<string>();
            void Part(ReminderType type, string text)
            {
                var n = events.Count(e => e.Type == type);
                if (n > 0) parts.Add(n + " " + text);
            }
            Part(ReminderType.Overdue, "overdue");
            Part(ReminderType.Waiting, "waiting too long");
            Part(ReminderType.DueToday, "due today");
            Part(ReminderType.Launch, "launch at risk");
            Part(ReminderType.Supplier, "due soon");
            return string.Join(", ", parts);
        }

        private Msg BuildMessage(List<ReminderEvent> events)
        {
            var ordered = events
                .OrderBy(e => e.Type)
                .ThenByDescending(e => e.SortDays)
                .ThenBy(e => e.Title, StringComparer.Ordinal)
                .ToList();
            var summary = SummaryOf(ordered);

            var rows = new List<(string Title, string Sub)>();
            foreach (var e in ordered.Take(FvReminderRules.PushMaxRows)) rows.Add((e.Title, e.Sub));
            var more = ordered.Count - FvReminderRules.PushMaxRows;
            if (more > 0) rows.Add(("and " + more + " more", "Open Flowverge to see them all."));

            var heading = "A reminder from Flowverge";
            return new Msg
            {
                Title = Clip("Reminder: " + summary, 200),
                Short = Clip(summary + ". Open Flowverge to see them.", 170),
                Text = FvMail.Text(heading, summary + ".", rows, OpenUrl()),
                Html = FvMail.Page(heading, summary + ".", rows, "Open Flowverge", OpenUrl(), Footer())
            };
        }

        // Adds the outbox rows for one person. Returns how many real messages were queued.
        private int AddRows(AppUser user, NotificationPref pref, bool hasDevice, Msg m, bool ignoreCategory)
        {
            var categoryOn = ignoreCategory || pref.Reminders;
            var channels = new List<string>();
            if (categoryOn)
            {
                if (pref.EmailOn && _o.EmailConfigured && _o.EmailAllowed(user.Email)) channels.Add("Email");
                if (pref.PushOn && hasDevice) channels.Add("Push");
            }
            if (channels.Count == 0) channels.Add("None");

            var reason = channels[0] == "None"
                ? Clip(FvNotifyReasons.WhyNothing(_o, user, pref, hasDevice, categoryOn, false, true), 300)
                : string.Empty;
            var key = "reminder:" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ":" + Guid.NewGuid().ToString("N").Substring(0, 8);

            foreach (var channel in channels)
            {
                _db.NotificationOutboxes.Add(new NotificationOutbox
                {
                    UserId = user.Id,
                    Kind = "reminder",
                    Channel = channel,
                    DedupeKey = key,
                    Title = Clip(m.Title, 200),
                    Body = channel == "Email" ? m.Text : m.Short,
                    Html = channel == "Email" ? m.Html : string.Empty,
                    Url = OpenUrl(),
                    Status = channel == "None" ? "Skipped" : "Pending",
                    Error = channel == "None" ? reason : string.Empty,
                    CreatedAt = DateTime.UtcNow
                });
            }
            return channels.Count(c => c != "None");
        }

        // ------------------------------------------------------------------
        // The scheduled run (called by NotifyService every minute)
        // ------------------------------------------------------------------
        public async Task<int> QueueAsync(CancellationToken ct)
        {
            try
            {
                var now = DateTime.UtcNow;
                var baseline = await _db.NotifySettings.FirstOrDefaultAsync(s => s.Key == BaselineKey, ct);
                var silent = baseline == null;   // the very first run only notes what already exists, so nobody gets a flood
                if (!silent && !FvReminderRules.InWindow(now)) return 0;

                var input = await LoadAsync(now, false, ct);
                var events = FvReminderRules.Build(input);

                var prefs = await _db.NotificationPrefs.AsNoTracking().ToDictionaryAsync(p => p.UserId, ct);
                var deviceUsers = new HashSet<int>(await _db.PushDevices.AsNoTracking().Select(d => d.UserId).Distinct().ToListAsync(ct));
                var users = input.Users.ToDictionary(u => u.Id);

                var queued = 0;
                foreach (var group in events.GroupBy(e => e.UserId))
                {
                    if (!users.TryGetValue(group.Key, out var user)) continue;

                    foreach (var e in group)
                    {
                        _db.ReminderMarks.Add(new ReminderMark { UserId = group.Key, EventKey = e.Key, CreatedAt = now });
                    }

                    var visible = group.Where(e => !e.Silent).ToList();
                    if (silent || visible.Count == 0) continue;

                    var pref = prefs.TryGetValue(group.Key, out var found) ? found : new NotificationPref { UserId = group.Key };
                    queued += AddRows(user, pref, deviceUsers.Contains(group.Key), BuildMessage(visible), false);
                }

                if (silent) _db.NotifySettings.Add(new NotifySetting { Key = BaselineKey, Value = "1" });
                await _db.SaveChangesAsync(ct);
                return queued;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _db.ChangeTracker.Clear();
                _log.LogWarning(ex, "Due-date reminders could not be checked. They will be tried again.");
                return 0;
            }
        }

        // ------------------------------------------------------------------
        // "Send me my reminders now": everything that applies to this person at this moment
        // ------------------------------------------------------------------
        public sealed record SendNowResult(int Queued, int Items, string Message);

        public async Task<SendNowResult> SendNowAsync(AppUser user, CancellationToken ct)
        {
            var input = await LoadAsync(DateTime.UtcNow, true, ct);
            var mine = FvReminderRules.Build(input).Where(e => e.UserId == user.Id && !e.Silent).ToList();
            if (mine.Count == 0)
                return new SendNowResult(0, 0, "Nothing is overdue, due today or waiting on you right now, so there is nothing to remind you about.");

            var pref = await _db.NotificationPrefs.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == user.Id, ct)
                       ?? new NotificationPref { UserId = user.Id };
            var hasDevice = await _db.PushDevices.AsNoTracking().AnyAsync(d => d.UserId == user.Id, ct);

            var queued = AddRows(user, pref, hasDevice, BuildMessage(mine), true);
            if (queued == 0)
            {
                _db.ChangeTracker.Clear();
                return new SendNowResult(0, mine.Count, "Nothing could be sent. Turn on email (and make sure your address is allowed) or push on this device first.");
            }
            await _db.SaveChangesAsync(ct);
            return new SendNowResult(queued, mine.Count, "Reminder sent. It lists " + mine.Count + (mine.Count == 1 ? " item." : " items."));
        }
    }
}
