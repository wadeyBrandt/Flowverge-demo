using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Flowverge.Api.Data;
using Flowverge.Api.Models;
using Flowverge.Api.Security;

namespace Flowverge.Api.Services
{
    public sealed record RunSummary(bool Busy, int Queued, int Sent, int Failed, int Skipped);

    public sealed class NotifyService
    {
        private const int MaxAttempts = 3;
        private const int RetryMinutes = 3;

        private static readonly SemaphoreSlim RunGate = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim DeliverGate = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim KeyGate = new SemaphoreSlim(1, 1);
        private static (string Pub, string Priv)? _vapid;

        // South Africa is UTC+2 all year, so no daylight-saving rules are needed.
        private static readonly TimeSpan SaOffset = TimeSpan.FromHours(2);

        private readonly FlowvergeDbContext _db;
        private readonly NotifyOptions _o;
        private readonly ResendEmailSender _email;
        private readonly WebPushSender _push;
        private readonly ReminderService _reminders;
        private readonly ILogger<NotifyService> _log;

        public NotifyService(
            FlowvergeDbContext db,
            NotifyOptions options,
            ResendEmailSender email,
            WebPushSender push,
            ReminderService reminders,
            ILogger<NotifyService> log)
        {
            _db = db;
            _o = options;
            _email = email;
            _push = push;
            _log = log;
            _reminders = reminders;
        }

        // ------------------------------------------------------------------
        // Small helpers
        // ------------------------------------------------------------------
        private static string Clip(string? s, int n)
        {
            var t = (s ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length > n ? t.Substring(0, n - 1) + "..." : t;
        }

        private static string StageLabel(string? stage)
        {
            switch (stage)
            {
                case "Intake": return "Getting Started";
                case "Approval": return "Brand Approval";
                case "Production": return "In Production";
                case "SupplierDelivery": return "Supplier & Delivery";
                case "Completed": return "Delivered";
                default: return stage ?? string.Empty;
            }
        }

        private static string Day(DateTime utc)
        {
            return utc.Add(SaOffset).ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        }

        private static string Ref(WorkItem item)
        {
            return string.IsNullOrWhiteSpace(item.ReferenceCode) ? item.Title : item.ReferenceCode + " " + item.Title;
        }

        private string OpenUrl()
        {
            return string.IsNullOrEmpty(_o.BaseUrl) ? "/" : _o.BaseUrl + "/";
        }

        private static string Footer()
        {
            return "You are getting this because of your Flowverge notification settings. Change them any time from the profile menu: Notification settings.";
        }

        // ------------------------------------------------------------------
        // Settings stored in the database
        // ------------------------------------------------------------------
        private async Task<string?> GetSettingAsync(string key, CancellationToken ct)
        {
            var row = await _db.NotifySettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct);
            return row?.Value;
        }

        private async Task SetSettingAsync(string key, string value, CancellationToken ct)
        {
            var row = await _db.NotifySettings.FirstOrDefaultAsync(s => s.Key == key, ct);
            if (row == null) _db.NotifySettings.Add(new NotifySetting { Key = key, Value = value });
            else row.Value = value;
            await _db.SaveChangesAsync(ct);
        }

        // The push keys: from the environment if they are set there, otherwise created once and kept.
        public async Task<(string Pub, string Priv)> GetVapidAsync(CancellationToken ct = default)
        {
            if (!string.IsNullOrWhiteSpace(_o.VapidPublic) && !string.IsNullOrWhiteSpace(_o.VapidPrivate))
                return (_o.VapidPublic!, _o.VapidPrivate!);
            if (_vapid.HasValue) return _vapid.Value;

            await KeyGate.WaitAsync(ct);
            try
            {
                if (_vapid.HasValue) return _vapid.Value;

                var pub = await GetSettingAsync("vapidPublic", ct);
                var priv = await GetSettingAsync("vapidPrivate", ct);
                if (string.IsNullOrWhiteSpace(pub) || string.IsNullOrWhiteSpace(priv))
                {
                    var made = WebPushSender.NewKeys();
                    pub = made.Public;
                    priv = made.Private;
                    await SetSettingAsync("vapidPublic", pub, ct);
                    await SetSettingAsync("vapidPrivate", priv, ct);
                }

                _vapid = (pub!, priv!);
                return _vapid.Value;
            }
            finally
            {
                KeyGate.Release();
            }
        }

        // ------------------------------------------------------------------
        // The run: look for things people should hear about, queue them, send them
        // ------------------------------------------------------------------
        public async Task<RunSummary> RunOnceAsync(CancellationToken ct = default)
        {
            if (!await RunGate.WaitAsync(0, ct)) return new RunSummary(true, 0, 0, 0, 0);
            try
            {
                var queued = await ReconcileAsync(ct);
                queued += await _reminders.QueueAsync(ct);
                var sent = await DeliverAsync(ct);
                return new RunSummary(false, queued, sent.Sent, sent.Failed, sent.Skipped);
            }
            finally
            {
                RunGate.Release();
            }
        }

        private sealed class Ctx
        {
            public Dictionary<int, NotificationPref> Prefs = new Dictionary<int, NotificationPref>();
            public HashSet<int> Devices = new HashSet<int>();
            public HashSet<string> Seen = new HashSet<string>();
            public bool Silent;
            public int Queued;
        }

        private sealed class Msg
        {
            public string Title = string.Empty;
            public string Short = string.Empty;       // for push
            public string EmailText = string.Empty;   // plain-text version of the email
            public string Html = string.Empty;
        }

        private sealed class Route
        {
            public List<AppUser> Approvers = new List<AppUser>();
            public int Step;
            public bool Routed;
            public string[] Steps = Array.Empty<string>();
        }

        private static NotificationPref PrefFor(Ctx c, int userId)
        {
            return c.Prefs.TryGetValue(userId, out var p) ? p : new NotificationPref { UserId = userId };
        }

        // Who has to act on this request right now?
        private static Route RouteFor(WorkItem item, ApprovalPlan? plan, List<ApprovalDecision> decisions, List<AppUser> users)
        {
            var route = new Route();
            var steps = plan == null ? Array.Empty<string>() : FvApproval.Split(plan.Steps);
            var routed = plan != null && steps.Length > 0 && plan.CurrentStep >= 0 && plan.CurrentStep < steps.Length;
            route.Steps = steps;
            route.Routed = routed;
            route.Step = routed ? plan!.CurrentStep : 0;

            var roles = routed
                ? new[] { steps[route.Step] }
                : new[] { FvRoles.BrandLead, FvRoles.Executive };
            var decided = new HashSet<int>(decisions.Where(d => d.WorkItemId == item.Id).Select(d => d.DecidedByUserId));

            foreach (var u in users)
            {
                if (u.WorkspaceId != item.WorkspaceId) continue;
                if (!roles.Contains(u.Role)) continue;
                if (FvAuth.SameName(item.OwnerName, u.FullName)) continue;          // nobody approves their own request
                if (routed && decided.Contains(u.Id)) continue;                     // a different person must approve each step
                route.Approvers.Add(u);
            }
            return route;
        }

        private async Task<Ctx> LoadCtxAsync(bool silent, CancellationToken ct)
        {
            var c = new Ctx { Silent = silent };
            var prefs = await _db.NotificationPrefs.AsNoTracking().ToListAsync(ct);
            foreach (var p in prefs) c.Prefs[p.UserId] = p;

            var devices = await _db.PushDevices.AsNoTracking().Select(d => d.UserId).Distinct().ToListAsync(ct);
            foreach (var id in devices) c.Devices.Add(id);

            var cutoff = DateTime.UtcNow.AddDays(-90);
            var seen = await _db.NotificationOutboxes.AsNoTracking()
                .Where(o => o.CreatedAt >= cutoff)
                .Select(o => new { o.UserId, o.DedupeKey })
                .ToListAsync(ct);
            foreach (var s in seen) c.Seen.Add(s.UserId + "|" + s.DedupeKey);
            return c;
        }

        // Records the event for this person, once, on each channel they have switched on.
        private void Queue(Ctx c, AppUser u, string kind, string key, bool categoryOn, bool allowPush, Msg m)
        {
            var seenKey = u.Id + "|" + key;
            if (c.Seen.Contains(seenKey)) return;
            c.Seen.Add(seenKey);

            var pref = PrefFor(c, u.Id);
            var channels = new List<string>();
            if (!c.Silent && categoryOn)
            {
                if (pref.EmailOn && _o.EmailConfigured && _o.EmailAllowed(u.Email)) channels.Add("Email");
                if (allowPush && pref.PushOn && c.Devices.Contains(u.Id)) channels.Add("Push");
            }
            if (channels.Count == 0) channels.Add("None");

            // Why nothing could be sent, so the Delivery status panel can say so
            var noneReason = (channels.Count == 1 && channels[0] == "None")
                ? Clip(FvNotifyReasons.WhyNothing(_o, u, pref, c.Devices.Contains(u.Id), categoryOn, c.Silent, allowPush), 300)
                : string.Empty;

            foreach (var channel in channels)
            {
                _db.NotificationOutboxes.Add(new NotificationOutbox
                {
                    UserId = u.Id,
                    Kind = kind,
                    Channel = channel,
                    DedupeKey = key,
                    Title = Clip(m.Title, 200),
                    Body = channel == "Email" ? m.EmailText : m.Short,
                    Html = channel == "Email" ? m.Html : string.Empty,
                    Url = OpenUrl(),
                    Status = channel == "None" ? "Skipped" : "Pending",
                    Error = channel == "None" ? noneReason : string.Empty,
                    CreatedAt = DateTime.UtcNow
                });
                if (channel != "None") c.Queued++;
            }
        }

        private Msg WaitMsg(WorkItem item, Route route)
        {
            var step = route.Routed
                ? " Step " + (route.Step + 1) + " of " + route.Steps.Length + " (" + FvApproval.Label(route.Steps[route.Step]) + ")."
                : string.Empty;
            var sub = "Requested by " + item.OwnerName + ". Due " + Day(item.DueDate) + "." + step;
            var rows = new[] { (Title: Ref(item), Sub: sub) };
            var title = "Waiting for you: " + Ref(item);
            return new Msg
            {
                Title = title,
                Short = Clip("Requested by " + item.OwnerName + ". Due " + Day(item.DueDate) + "." + step, 170),
                EmailText = FvMail.Text("A request is waiting for your sign-off", string.Empty, rows, OpenUrl()),
                Html = FvMail.Page("A request is waiting for your sign-off", "Please review it and approve it or ask for changes.", rows, "Open Flowverge", OpenUrl(), Footer())
            };
        }

        private Msg SupplierMsg(WorkItem item)
        {
            var sub = "From " + item.OwnerName + ". Due " + Day(item.DueDate) + ". Status: " + item.SupplierDeliverableStatus + ".";
            var rows = new[] { (Title: Ref(item), Sub: sub) };
            return new Msg
            {
                Title = "New work for you: " + Ref(item),
                Short = Clip(sub, 170),
                EmailText = FvMail.Text("New work has been handed to you", string.Empty, rows, OpenUrl()),
                Html = FvMail.Page("New work has been handed to you", "Open it to update the delivery status as you go.", rows, "Open Flowverge", OpenUrl(), Footer())
            };
        }

        private Msg DecisionMsg(WorkItem item, ActivityLog log)
        {
            var actor = string.IsNullOrWhiteSpace(log.ActorName) ? "Someone" : log.ActorName;
            string title, heading, detail;
            if (log.ActionType == "ChangesRequested")
            {
                title = "Changes requested: " + Ref(item);
                heading = "Changes were requested on your request";
                detail = actor + " sent it back to " + StageLabel("Production") + ".";
                var note = item.ApprovalNotes ?? string.Empty;
                if (note.StartsWith("Brand checklist:", StringComparison.OrdinalIgnoreCase))
                    detail += " " + Clip(note.Substring("Brand checklist:".Length), 200);
            }
            else if (item.Stage == "Approval")
            {
                title = "Step approved: " + Ref(item);
                heading = "One approval step is done";
                detail = actor + " approved a step. It is still in " + StageLabel("Approval") + ".";
            }
            else
            {
                title = "Approved: " + Ref(item);
                heading = "Your request was approved";
                detail = actor + " approved it. It is now in " + StageLabel(item.Stage) + ".";
            }

            var rows = new[] { (Title: Ref(item), Sub: detail) };
            return new Msg
            {
                Title = title,
                Short = Clip(detail, 170),
                EmailText = FvMail.Text(heading, string.Empty, rows, OpenUrl()),
                Html = FvMail.Page(heading, string.Empty, rows, "Open Flowverge", OpenUrl(), Footer())
            };
        }

        private Msg WithdrawnMsg(WorkItem item, ActivityLog log)
        {
            var actor = string.IsNullOrWhiteSpace(log.ActorName) ? "The owner" : log.ActorName;
            var detail = actor + " withdrew this request, so it no longer needs your sign-off.";
            var rows = new[] { (Title: Ref(item), Sub: detail) };
            return new Msg
            {
                Title = "Withdrawn: " + Ref(item),
                Short = Clip(detail, 170),
                EmailText = FvMail.Text("A request you were asked to approve was withdrawn", string.Empty, rows, OpenUrl()),
                Html = FvMail.Page("A request you were asked to approve was withdrawn", "There is nothing for you to do.", rows, "Open Flowverge", OpenUrl(), Footer())
            };
        }

        // ------------------------------------------------------------------
        // Looking for things to tell people
        // ------------------------------------------------------------------
        public async Task<int> ReconcileAsync(CancellationToken ct)
        {
            var baselineDone = (await GetSettingAsync("baselineDone", ct)) == "1";
            var silent = !baselineDone;   // the very first run only notes what already exists, so nobody gets a flood

            var users = await _db.Users.AsNoTracking().ToListAsync(ct);
            if (users.Count == 0) return 0;

            var c = await LoadCtxAsync(silent, ct);
            var active = await _db.WorkItems.AsNoTracking().Where(i => i.Stage != "Completed" && i.Stage != "Withdrawn").ToListAsync(ct);
            var ids = active.Select(i => i.Id).ToList();
            var plans = await _db.ApprovalPlans.AsNoTracking().Where(p => ids.Contains(p.WorkItemId)).ToListAsync(ct);
            var decisions = await _db.ApprovalDecisions.AsNoTracking().Where(d => ids.Contains(d.WorkItemId)).ToListAsync(ct);

            // 1. Work waiting for an approver
            foreach (var item in active.Where(i => i.Stage == "Approval"))
            {
                var plan = plans.FirstOrDefault(p => p.WorkItemId == item.Id);
                var route = RouteFor(item, plan, decisions, users);
                foreach (var u in route.Approvers)
                {
                    var key = "wait:" + item.Id + ":" + route.Step;
                    if (c.Seen.Contains(u.Id + "|" + key)) continue;
                    Queue(c, u, "wait", key, PrefFor(c, u.Id).Waiting, true, WaitMsg(item, route));
                }
            }

            // 2. Work handed to an outside supplier
            foreach (var item in active.Where(i => i.Stage == "SupplierDelivery" && FvApproval.IsExternalSupplier(i.SupplierName)))
            {
                foreach (var u in users.Where(x => x.Role == FvRoles.Supplier && x.WorkspaceId == item.WorkspaceId))
                {
                    var key = "supplier:" + item.Id;
                    if (c.Seen.Contains(u.Id + "|" + key)) continue;
                    var asUser = new FvUser { Id = u.Id, WorkspaceId = u.WorkspaceId, FullName = u.FullName, Email = u.Email, Role = u.Role, RoleLabel = u.RoleLabel };
                    if (!FvAuth.SupplierMatches(asUser, item.SupplierName)) continue;
                    Queue(c, u, "supplier", key, PrefFor(c, u.Id).Waiting, true, SupplierMsg(item));
                }
            }

            // 3. Decisions on someone's own request (read from the Activity Log)
            await ReconcileDecisionsAsync(c, users, silent, ct);

            // 4. The morning summary
            if (!silent) QueueDigests(c, users, active, plans, decisions);

            await _db.SaveChangesAsync(ct);
            if (silent) await SetSettingAsync("baselineDone", "1", ct);
            return c.Queued;
        }

        private async Task ReconcileDecisionsAsync(Ctx c, List<AppUser> users, bool silent, CancellationToken ct)
        {
            var cursorText = await GetSettingAsync("activityCursor", ct);
            var hasCursor = int.TryParse(cursorText, out var cursor);

            if (silent || !hasCursor)
            {
                var max = await _db.ActivityLogs.AsNoTracking().MaxAsync(l => (int?)l.Id, ct) ?? 0;
                await SetSettingAsync("activityCursor", max.ToString(CultureInfo.InvariantCulture), ct);
                return;
            }

            var logs = await _db.ActivityLogs.AsNoTracking()
                .Where(l => l.Id > cursor && (l.ActionType == "Approved" || l.ActionType == "ChangesRequested" || l.ActionType == "Withdrawn"))
                .OrderBy(l => l.Id)
                .Take(200)
                .ToListAsync(ct);

            var last = cursor;
            foreach (var log in logs)
            {
                last = log.Id;
                var item = await _db.WorkItems.AsNoTracking()
                    .FirstOrDefaultAsync(i => i.WorkspaceId == log.WorkspaceId && i.ReferenceCode == log.ReferenceCode, ct);
                if (item == null) continue;

                if (log.ActionType == "Withdrawn")
                {
                    var waitPrefix = "|wait:" + item.Id + ":";
                    foreach (var u in users.Where(x => x.WorkspaceId == item.WorkspaceId && x.Role != FvRoles.Supplier))
                    {
                        var prefix = u.Id + waitPrefix;
                        if (!c.Seen.Any(s => s.StartsWith(prefix, StringComparison.Ordinal))) continue;   // only people who were asked to approve it
                        if (FvAuth.SameName(log.ActorName, u.FullName)) continue;
                        Queue(c, u, "withdrawn", "withdrawn:" + log.Id, PrefFor(c, u.Id).Waiting, true, WithdrawnMsg(item, log));
                    }
                    continue;
                }

                foreach (var u in users.Where(x => x.WorkspaceId == item.WorkspaceId && x.Role != FvRoles.Supplier))
                {
                    if (!FvAuth.SameName(item.OwnerName, u.FullName)) continue;       // only the person who owns the request
                    if (FvAuth.SameName(log.ActorName, u.FullName)) continue;          // not for their own action
                    Queue(c, u, "decision", "decision:" + log.Id, PrefFor(c, u.Id).Decisions, true, DecisionMsg(item, log));
                }
            }

            // Moving the marker forward also saves the messages queued above
            var newest = logs.Count > 0 ? last : cursor;
            if (newest != cursor) await SetSettingAsync("activityCursor", newest.ToString(CultureInfo.InvariantCulture), ct);
        }

        // ------------------------------------------------------------------
        // The morning summary (07:30 South African time)
        // ------------------------------------------------------------------
        private sealed class Digest
        {
            public List<WorkItem> Waiting = new List<WorkItem>();
            public List<WorkItem> Overdue = new List<WorkItem>();
            public List<WorkItem> DueSoon = new List<WorkItem>();
            public int Total => Waiting.Count + Overdue.Count + DueSoon.Count;
        }

        private Digest BuildDigest(AppUser u, List<AppUser> users, List<WorkItem> active, List<ApprovalPlan> plans, List<ApprovalDecision> decisions, DateTime nowUtc)
        {
            var d = new Digest();
            var soon = nowUtc.AddHours(48);

            foreach (var item in active.Where(i => i.Stage == "Approval" && i.WorkspaceId == u.WorkspaceId))
            {
                var route = RouteFor(item, plans.FirstOrDefault(p => p.WorkItemId == item.Id), decisions, users);
                if (route.Approvers.Any(a => a.Id == u.Id)) d.Waiting.Add(item);
            }

            foreach (var item in active.Where(i => i.WorkspaceId == u.WorkspaceId && FvAuth.SameName(i.OwnerName, u.FullName)))
            {
                if (item.DueDate < nowUtc) d.Overdue.Add(item);
                else if (item.DueDate <= soon) d.DueSoon.Add(item);
            }

            d.Waiting = d.Waiting.OrderBy(i => i.DueDate).ToList();
            d.Overdue = d.Overdue.OrderBy(i => i.DueDate).ToList();
            d.DueSoon = d.DueSoon.OrderBy(i => i.DueDate).ToList();
            return d;
        }

        private Msg DigestMsg(Digest d)
        {
            var parts = new List<string>();
            if (d.Waiting.Count > 0) parts.Add(d.Waiting.Count + " waiting for you");
            if (d.Overdue.Count > 0) parts.Add(d.Overdue.Count + " overdue");
            if (d.DueSoon.Count > 0) parts.Add(d.DueSoon.Count + " due soon");
            var summary = string.Join(", ", parts);

            var rows = new List<(string Title, string Sub)>();
            foreach (var i in d.Waiting.Take(8)) rows.Add(("Waiting for you: " + Ref(i), "Requested by " + i.OwnerName + ". Due " + Day(i.DueDate) + "."));
            foreach (var i in d.Overdue.Take(8)) rows.Add(("Overdue: " + Ref(i), "Was due " + Day(i.DueDate) + ". Now in " + StageLabel(i.Stage) + "."));
            foreach (var i in d.DueSoon.Take(8)) rows.Add(("Due soon: " + Ref(i), "Due " + Day(i.DueDate) + ". Now in " + StageLabel(i.Stage) + "."));

            var heading = "Your Flowverge summary";
            return new Msg
            {
                Title = "Your Flowverge summary: " + summary,
                Short = Clip(summary + ". Open Flowverge to see them.", 170),
                EmailText = FvMail.Text(heading, summary + ".", rows, OpenUrl()),
                Html = FvMail.Page(heading, summary + ".", rows, "Open Flowverge", OpenUrl(), Footer())
            };
        }

        private void QueueDigests(Ctx c, List<AppUser> users, List<WorkItem> active, List<ApprovalPlan> plans, List<ApprovalDecision> decisions)
        {
            var nowUtc = DateTime.UtcNow;
            var time = nowUtc.TimeOfDay;
            if (time < TimeSpan.FromHours(5.5) || time >= TimeSpan.FromHours(18)) return;   // 07:30 to 20:00 in South Africa

            var dateKey = nowUtc.Add(SaOffset).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            foreach (var u in users.Where(x => x.Role != FvRoles.Supplier && x.Role != FvRoles.SiteAdmin))
            {
                var key = "digest:" + dateKey;
                if (c.Seen.Contains(u.Id + "|" + key)) continue;

                var digest = BuildDigest(u, users, active, plans, decisions, nowUtc);
                if (digest.Total == 0)
                {
                    c.Seen.Add(u.Id + "|" + key);   // nothing to say today; do not look again until tomorrow
                    continue;
                }
                Queue(c, u, "digest", key, PrefFor(c, u.Id).Digest, true, DigestMsg(digest));
            }
        }

        // "Send me my summary now" (for trying it out)
        public async Task<(bool Any, string Message)> SendDigestNowAsync(AppUser user, CancellationToken ct)
        {
            var users = await _db.Users.AsNoTracking().ToListAsync(ct);
            var active = await _db.WorkItems.AsNoTracking().Where(i => i.Stage != "Completed" && i.Stage != "Withdrawn").ToListAsync(ct);
            var ids = active.Select(i => i.Id).ToList();
            var plans = await _db.ApprovalPlans.AsNoTracking().Where(p => ids.Contains(p.WorkItemId)).ToListAsync(ct);
            var decisions = await _db.ApprovalDecisions.AsNoTracking().Where(d => ids.Contains(d.WorkItemId)).ToListAsync(ct);

            var digest = BuildDigest(user, users, active, plans, decisions, DateTime.UtcNow);
            if (digest.Total == 0) return (false, "Nothing is waiting for you, overdue or due soon right now, so there is no summary to send.");

            var c = await LoadCtxAsync(false, ct);
            Queue(c, user, "digest", "digesttest:" + Guid.NewGuid().ToString("N"), true, true, DigestMsg(digest));
            if (c.Queued == 0)
                return (false, "Nothing could be sent. Turn on email (and make sure your address is allowed) or push on this device first.");
            await _db.SaveChangesAsync(ct);
            await DeliverAsync(ct, user.Id, "digest");
            return (true, "Summary sent. It lists " + digest.Total + (digest.Total == 1 ? " item." : " items."));
        }

        // ------------------------------------------------------------------
        // Reset-password email (goes through the same outbox)
        // ------------------------------------------------------------------
        public async Task QueueResetEmailAsync(AppUser user, string link, CancellationToken ct)
        {
            var rows = new List<(string Title, string Sub)>();
            var html = FvMail.Page(
                "Choose a new password",
                "Someone asked to reset the password for your Flowverge account. Use the button below to choose a new one. The link works once and expires in 60 minutes.",
                rows, "Choose a new password", link,
                "If you did not ask for this, you can ignore this email and your password stays the same.");

            _db.NotificationOutboxes.Add(new NotificationOutbox
            {
                UserId = user.Id,
                Kind = "reset",
                Channel = "Email",
                DedupeKey = "reset:" + Guid.NewGuid().ToString("N"),
                Title = "Reset your Flowverge password",
                Body = FvMail.Text("Choose a new password", "Open this link to choose a new password. It works once and expires in 60 minutes.", rows, link),
                Html = html,
                Url = link,
                Status = "Pending",
                CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
            NotifyDispatcher.Poke();
        }

        // ------------------------------------------------------------------
        // A test message to the person pressing the button
        // ------------------------------------------------------------------
        public sealed record TestResult(string Status, string Message);

        public async Task<(TestResult Email, TestResult Push)> SendTestAsync(AppUser user, CancellationToken ct)
        {
            var c = await LoadCtxAsync(false, ct);
            var rows = new List<(string Title, string Sub)> { ("This is a test", "If you can read this, notifications are working for " + user.FullName + ".") };
            var msg = new Msg
            {
                Title = "Flowverge test notification",
                Short = "If you can read this, notifications are working for you.",
                EmailText = FvMail.Text("Flowverge test notification", "This is a test message.", rows, OpenUrl()),
                Html = FvMail.Page("Flowverge test notification", "This is a test message from Flowverge.", rows, "Open Flowverge", OpenUrl(), Footer())
            };

            var emailReason = string.Empty;
            var pushReason = string.Empty;

            if (!_o.EmailConfigured) emailReason = "Email is not set up on the server yet.";
            else if (!_o.EmailAllowed(user.Email)) emailReason = "Email to " + user.Email + " is not switched on yet. Ask your administrator.";
            if (!c.Devices.Contains(user.Id)) pushReason = "No device is registered. Turn on notifications for this device first.";

            var key = "test:" + Guid.NewGuid().ToString("N");
            if (emailReason.Length == 0) AddRow(user, "test", "Email", key, msg);
            if (pushReason.Length == 0) AddRow(user, "test", "Push", key, msg);
            await _db.SaveChangesAsync(ct);
            await DeliverAsync(ct, user.Id, "test");

            var rowsNow = await _db.NotificationOutboxes.AsNoTracking().Where(o => o.UserId == user.Id && o.DedupeKey == key).ToListAsync(ct);
            return (Describe(rowsNow, "Email", emailReason), Describe(rowsNow, "Push", pushReason));
        }

        private void AddRow(AppUser u, string kind, string channel, string key, Msg m)
        {
            _db.NotificationOutboxes.Add(new NotificationOutbox
            {
                UserId = u.Id,
                Kind = kind,
                Channel = channel,
                DedupeKey = key,
                Title = Clip(m.Title, 200),
                Body = channel == "Email" ? m.EmailText : m.Short,
                Html = channel == "Email" ? m.Html : string.Empty,
                Url = OpenUrl(),
                Status = "Pending",
                CreatedAt = DateTime.UtcNow
            });
        }

        private static TestResult Describe(List<NotificationOutbox> rows, string channel, string reason)
        {
            if (reason.Length > 0) return new TestResult("Unavailable", reason);
            var row = rows.FirstOrDefault(r => r.Channel == channel);
            if (row == null) return new TestResult("Unavailable", "Nothing was sent.");
            if (row.Status == "Sent") return new TestResult("Sent", "Sent. Check your " + (channel == "Email" ? "inbox." : "device."));
            if (row.Status == "Pending") return new TestResult("Waiting", string.IsNullOrEmpty(row.Error) ? "Queued. It will be sent shortly." : "Could not send yet: " + row.Error);
            return new TestResult(row.Status, string.IsNullOrEmpty(row.Error) ? "It was not sent." : row.Error);
        }

        // ------------------------------------------------------------------
        // Sending what is waiting
        // ------------------------------------------------------------------
        private sealed class Counters
        {
            public int Sent;
            public int Failed;
            public int Skipped;
            public int EmailsToday;
        }

        public async Task<(int Sent, int Failed, int Skipped)> DeliverAsync(CancellationToken ct, int? onlyUserId = null, string? onlyKind = null)
        {
            await DeliverGate.WaitAsync(ct);
            try
            {
                var now = DateTime.UtcNow;
                var retryCutoff = now.AddMinutes(-RetryMinutes);
                var query = _db.NotificationOutboxes
                    .Where(o => o.Status == "Pending" && o.Attempts < MaxAttempts && (o.LastAttemptAt == null || o.LastAttemptAt <= retryCutoff));
                if (onlyUserId.HasValue) query = query.Where(o => o.UserId == onlyUserId.Value);
                if (onlyKind != null) query = query.Where(o => o.Kind == onlyKind);

                var rows = await query.OrderBy(o => o.Id).Take(40).ToListAsync(ct);
                var k = new Counters();
                if (rows.Count == 0) return (0, 0, 0);

                var userIds = rows.Select(r => r.UserId).Distinct().ToList();
                var users = await _db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, ct);

                var startOfDay = now.Date;
                k.EmailsToday = await _db.NotificationOutboxes.CountAsync(o => o.Channel == "Email" && o.Status == "Sent" && o.SentAt >= startOfDay, ct);

                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!users.TryGetValue(row.UserId, out var user))
                    {
                        row.Status = "Skipped";
                        row.Error = "That person no longer exists.";
                        k.Skipped++;
                    }
                    else if (row.Channel == "Email")
                    {
                        await DeliverEmailAsync(row, user, k, now, ct);
                    }
                    else if (row.Channel == "Push")
                    {
                        await DeliverPushAsync(row, now, k, ct);
                    }
                    else
                    {
                        row.Status = "Skipped";
                    }
                    await _db.SaveChangesAsync(ct);
                }
                return (k.Sent, k.Failed, k.Skipped);
            }
            finally
            {
                DeliverGate.Release();
            }
        }

        private async Task DeliverEmailAsync(NotificationOutbox row, AppUser user, Counters k, DateTime now, CancellationToken ct)
        {
            if (!_o.EmailConfigured)
            {
                row.Status = "Failed";
                row.Error = "Email is not set up on the server (RESEND_API_KEY is missing).";
                k.Failed++;
                return;
            }
            if (!_o.EmailAllowed(user.Email))
            {
                row.Status = "Skipped";
                row.Error = "This address is not on the allowed list (NOTIFY_EMAIL_ALLOW).";
                k.Skipped++;
                return;
            }
            var important = row.Kind == "reset" || row.Kind == "test";
            if (!important && k.EmailsToday >= _o.DailyEmailCap) return;   // stays waiting until the daily limit resets

            var result = await _email.SendAsync(user.Email, row.Title, row.Html, row.Body, ct);
            row.Attempts++;
            row.LastAttemptAt = now;
            if (result.Ok)
            {
                row.Status = "Sent";
                row.SentAt = now;
                row.Error = string.Empty;
                k.Sent++;
                k.EmailsToday++;
                if (row.Kind == "reset")
                {
                    row.Html = string.Empty;
                    row.Body = "(removed after sending)";
                    row.Url = string.Empty;
                }
                return;
            }

            row.Error = Clip(result.Error, 300);
            if (!result.Retry || row.Attempts >= MaxAttempts)
            {
                row.Status = "Failed";
                k.Failed++;
            }
        }

        private async Task DeliverPushAsync(NotificationOutbox row, DateTime now, Counters k, CancellationToken ct)
        {
            var devices = await _db.PushDevices.Where(d => d.UserId == row.UserId).ToListAsync(ct);
            if (devices.Count == 0)
            {
                row.Status = "Skipped";
                row.Error = "No device is registered for this person.";
                k.Skipped++;
                return;
            }

            var keys = await GetVapidAsync(ct);
            var payload = JsonSerializer.Serialize(new { title = Clip(row.Title, 100), body = Clip(row.Body, 180), url = row.Url, tag = row.DedupeKey });

            var any = false;
            var lastError = string.Empty;
            var gone = new List<PushDevice>();
            foreach (var device in devices)
            {
                var result = await _push.SendAsync(device, payload, keys.Pub, keys.Priv, _o.VapidSubject);
                if (result.Ok)
                {
                    any = true;
                    device.LastUsedAt = now;
                }
                else
                {
                    lastError = result.Error;
                    if (result.Gone) gone.Add(device);
                }
            }
            if (gone.Count > 0) _db.PushDevices.RemoveRange(gone);

            row.Attempts++;
            row.LastAttemptAt = now;
            if (any)
            {
                row.Status = "Sent";
                row.SentAt = now;
                row.Error = string.Empty;
                k.Sent++;
            }
            else if (gone.Count == devices.Count)
            {
                row.Status = "Skipped";
                row.Error = "Every device had been removed by its browser, so they were forgotten.";
                k.Skipped++;
            }
            else
            {
                row.Error = Clip(lastError, 300);
                if (row.Attempts >= MaxAttempts)
                {
                    row.Status = "Failed";
                    k.Failed++;
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // The background worker: checks every minute, and straight away when poked
    // ------------------------------------------------------------------
    public sealed class NotifyDispatcher : BackgroundService
    {
        public static readonly SemaphoreSlim Signal = new SemaphoreSlim(0, int.MaxValue);

        public static void Poke()
        {
            try
            {
                Signal.Release();
            }
            catch (SemaphoreFullException)
            {
                // already pending
            }
        }

        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<NotifyDispatcher> _log;

        public NotifyDispatcher(IServiceScopeFactory scopes, ILogger<NotifyDispatcher> log)
        {
            _scopes = scopes;
            _log = log;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(40), stoppingToken);   // let the database finish starting up
            }
            catch (OperationCanceledException)
            {
                return;
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<NotifyService>();
                    await service.RunOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "A notification run failed. It will be tried again.");
                }

                try
                {
                    await Signal.WaitAsync(TimeSpan.FromSeconds(60), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
