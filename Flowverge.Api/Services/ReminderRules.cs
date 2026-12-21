using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Flowverge.Api.Models;
using Flowverge.Api.Security;

namespace Flowverge.Api.Services
{
    public enum ReminderType
    {
        Overdue = 1,
        Waiting = 2,
        DueToday = 3,
        Launch = 4,
        Supplier = 5
    }

    public sealed class ReminderEvent
    {
        public int UserId { get; set; }
        public string Key { get; set; } = string.Empty;
        public ReminderType Type { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Sub { get; set; } = string.Empty;
        public int SortDays { get; set; }
        // A silent event is remembered but not put in the message (it stops a stronger reminder firing straight after)
        public bool Silent { get; set; }
    }

    public sealed class ReminderInput
    {
        public DateTime NowUtc { get; set; }
        public List<AppUser> Users { get; set; } = new List<AppUser>();
        public List<WorkItem> Items { get; set; } = new List<WorkItem>();
        public List<ApprovalPlan> Plans { get; set; } = new List<ApprovalPlan>();
        public List<ApprovalDecision> Decisions { get; set; } = new List<ApprovalDecision>();
        public List<Campaign> Campaigns { get; set; } = new List<Campaign>();
        public List<CampaignItem> Links { get; set; } = new List<CampaignItem>();
        public Dictionary<int, DateTime> EnteredApproval { get; set; } = new Dictionary<int, DateTime>();
        // "userId|eventKey" for every reminder already sent
        public HashSet<string> Seen { get; set; } = new HashSet<string>();
        // True for "send me my reminders now": list everything that applies, once each, ignoring what was sent before
        public bool Snapshot { get; set; }
    }

    // ------------------------------------------------------------------
    // Which reminders apply right now. No database code in here.
    //   Due today       owner, on the due date (the working day before, if it falls on a weekend)
    //   Overdue         owner, the first working day after the due date, again after 3 days
    //   Waiting         approver after 24 hours (and 48), the owner is told at 48 hours
    //   Supplier        supplier, the working day before it is due and on the day
    //   Launch at risk  Brand Leads and the campaign owner, from 7 days out and again at 2 days
    // Each reminder has a key. A key that was already sent is never sent again.
    // ------------------------------------------------------------------
    public static class FvReminderRules
    {
        public static readonly TimeSpan SaOffset = TimeSpan.FromHours(2);   // South Africa is UTC+2 all year
        public static readonly TimeSpan WindowStart = TimeSpan.FromHours(8);
        public static readonly TimeSpan WindowEnd = TimeSpan.FromHours(18);
        public const int WaitFirstHours = 24;
        public const int WaitSecondHours = 48;
        public const int OverdueNudgeDays = 3;
        public const int LaunchWarnDays = 7;
        public const int LaunchUrgentDays = 2;
        public const int PushMaxRows = 10;

        public static DateTime Local(DateTime utc)
        {
            return utc.Add(SaOffset);
        }

        public static DateTime LocalDay(DateTime utc)
        {
            return utc.Add(SaOffset).Date;
        }

        public static bool IsWorkday(DateTime day)
        {
            return day.DayOfWeek != DayOfWeek.Saturday && day.DayOfWeek != DayOfWeek.Sunday;
        }

        public static DateTime PrevWorkdayOrSame(DateTime day)
        {
            var d = day.Date;
            while (!IsWorkday(d)) d = d.AddDays(-1);
            return d;
        }

        public static DateTime PrevWorkday(DateTime day)
        {
            var d = day.Date.AddDays(-1);
            while (!IsWorkday(d)) d = d.AddDays(-1);
            return d;
        }

        // Reminders go out on working days between 08:00 and 18:00 South African time
        public static bool InWindow(DateTime nowUtc)
        {
            var local = Local(nowUtc);
            return IsWorkday(local.Date) && local.TimeOfDay >= WindowStart && local.TimeOfDay < WindowEnd;
        }

        private static string DayText(DateTime day, DateTime today)
        {
            if (day == today) return "today";
            if (day == today.AddDays(1)) return IsWorkday(day) ? "tomorrow" : "tomorrow (" + day.ToString("dddd", CultureInfo.InvariantCulture) + ")";
            return day.ToString("dddd d MMM", CultureInfo.InvariantCulture);
        }

        private static string Plural(int n, string one, string many)
        {
            return n + " " + (n == 1 ? one : many);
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

        private static string Ref(WorkItem item)
        {
            return string.IsNullOrWhiteSpace(item.ReferenceCode) ? item.Title : item.ReferenceCode + " " + item.Title;
        }

        private static string Waited(double hours)
        {
            if (hours < 48) return Plural((int)Math.Floor(hours), "hour", "hours");
            return Plural((int)Math.Floor(hours / 24), "day", "days");
        }

        public static List<ReminderEvent> Build(ReminderInput input)
        {
            var events = new List<ReminderEvent>();
            var added = new HashSet<string>();
            var now = input.NowUtc;
            var today = LocalDay(now);

            bool WasSent(AppUser u, string key)
            {
                return !input.Snapshot && input.Seen.Contains(u.Id + "|" + key);
            }

            void Add(AppUser u, string key, ReminderType type, string title, string sub, int sortDays, bool silent)
            {
                if (!added.Add(u.Id + "|" + key)) return;
                events.Add(new ReminderEvent { UserId = u.Id, Key = key, Type = type, Title = title, Sub = sub, SortDays = sortDays, Silent = silent });
            }

            // A first reminder and a stronger one later. Only one message goes out at a time.
            void TwoLevel(AppUser u, string firstKey, string secondKey, bool secondDue, ReminderType type, string title, string subFirst, string subSecond, int sortDays)
            {
                if (input.Snapshot)
                {
                    if (secondDue) Add(u, secondKey, type, title, subSecond, sortDays, false);
                    else Add(u, firstKey, type, title, subFirst, sortDays, false);
                    return;
                }

                var firstSent = WasSent(u, firstKey);
                var secondSent = WasSent(u, secondKey);
                if (!firstSent)
                {
                    if (secondDue)
                    {
                        // Late to the party: send the stronger wording once, and remember both
                        Add(u, firstKey, type, title, subSecond, sortDays, false);
                        Add(u, secondKey, type, title, subSecond, sortDays, true);
                    }
                    else
                    {
                        Add(u, firstKey, type, title, subFirst, sortDays, false);
                    }
                }
                else if (secondDue && !secondSent)
                {
                    Add(u, secondKey, type, title, subSecond, sortDays, false);
                }
            }

            foreach (var item in input.Items)
            {
                if (item.Stage == "Completed" || item.Stage == "Withdrawn") continue;

                var dueDay = LocalDay(item.DueDate);
                var dueKey = dueDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var label = Ref(item);

                var owners = input.Users
                    .Where(u => u.WorkspaceId == item.WorkspaceId && u.Role != FvRoles.Supplier && FvAuth.SameName(item.OwnerName, u.FullName))
                    .ToList();

                // ---- due today (the working day before, when the due date is a weekend)
                var remindDay = PrevWorkdayOrSame(dueDay);
                if (today == remindDay)
                {
                    var sub = "Due " + DayText(dueDay, today) + ". Now in " + StageLabel(item.Stage) + ".";
                    var dueKeyFull = "due0:" + item.Id + ":" + dueKey;
                    foreach (var u in owners)
                        if (!WasSent(u, dueKeyFull))
                            Add(u, dueKeyFull, ReminderType.DueToday, label, sub, 0, false);
                }

                // ---- overdue
                if (today > dueDay)
                {
                    var days = (int)(today - dueDay).TotalDays;
                    var was = dueDay.ToString("ddd d MMM", CultureInfo.InvariantCulture);
                    var subFirst = "Was due " + was + ", " + Plural(days, "day", "days") + " ago. Now in " + StageLabel(item.Stage) + ".";
                    var subSecond = "Still overdue after " + Plural(days, "day", "days") + " (was due " + was + "). Now in " + StageLabel(item.Stage) + ".";
                    foreach (var u in owners)
                        TwoLevel(u, "over1:" + item.Id + ":" + dueKey, "over3:" + item.Id + ":" + dueKey, days >= OverdueNudgeDays,
                            ReminderType.Overdue, label, subFirst, subSecond, days);
                }

                // ---- waiting in approval
                if (item.Stage == "Approval" && input.EnteredApproval.TryGetValue(item.Id, out var entered))
                {
                    var hours = (now - entered).TotalHours;
                    if (hours >= WaitFirstHours)
                    {
                        var plan = input.Plans.FirstOrDefault(p => p.WorkItemId == item.Id);
                        var steps = plan == null ? Array.Empty<string>() : FvApproval.Split(plan.Steps);
                        var routed = plan != null && steps.Length > 0 && plan.CurrentStep >= 0 && plan.CurrentStep < steps.Length;
                        var step = routed ? plan!.CurrentStep : 0;
                        var roles = routed ? new[] { steps[step] } : new[] { FvRoles.BrandLead, FvRoles.Executive };
                        var decided = new HashSet<int>(input.Decisions.Where(d => d.WorkItemId == item.Id).Select(d => d.DecidedByUserId));
                        var enteredKey = entered.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
                        var stepKey = item.Id + ":" + step + ":" + enteredKey;
                        var waitedText = Waited(hours);
                        var who = routed ? FvApproval.Label(steps[step]) : "a Brand Lead or CMO";

                        var approvers = input.Users
                            .Where(u => u.WorkspaceId == item.WorkspaceId
                                        && roles.Contains(u.Role)
                                        && !FvAuth.SameName(item.OwnerName, u.FullName)
                                        && !(routed && decided.Contains(u.Id)))
                            .ToList();

                        var subApprover = "Waiting " + waitedText + " for your sign-off. Requested by " + item.OwnerName + ". Due " + DayText(dueDay, today) + ".";
                        foreach (var u in approvers)
                            TwoLevel(u, "wait1:" + stepKey, "wait2:" + stepKey, hours >= WaitSecondHours, ReminderType.Waiting, label, subApprover, subApprover, 0);

                        if (hours >= WaitSecondHours)
                        {
                            var subOwner = "Still waiting for sign-off after " + waitedText + ". Waiting on " + who + ".";
                            foreach (var u in owners)
                                if (!WasSent(u, "waitown:" + stepKey))
                                    Add(u, "waitown:" + stepKey, ReminderType.Waiting, label, subOwner, 0, false);
                        }
                    }
                }

                // ---- supplier: the working day before it is due, and on the day
                if (item.Stage == "SupplierDelivery" && FvApproval.IsExternalSupplier(item.SupplierName))
                {
                    var status = item.SupplierDeliverableStatus ?? string.Empty;
                    var finished = status == "Delivered" || status == "Dispatched";
                    var dayBefore = PrevWorkday(remindDay);
                    if (!finished && (today == remindDay || today == dayBefore))
                    {
                        var onDay = today == remindDay;
                        var key = (onDay ? "sup0:" : "sup1:") + item.Id + ":" + dueKey;
                        var sub = "Due " + DayText(dueDay, today) + ". From " + item.OwnerName + ". Status: " + status + ".";
                        var suppliers = input.Users
                            .Where(u => u.WorkspaceId == item.WorkspaceId && u.Role == FvRoles.Supplier)
                            .Where(u => FvAuth.SupplierMatches(new FvUser { Id = u.Id, WorkspaceId = u.WorkspaceId, FullName = u.FullName, Email = u.Email, Role = u.Role, RoleLabel = u.RoleLabel }, item.SupplierName))
                            .ToList();
                        foreach (var u in suppliers)
                            if (!WasSent(u, key))
                                Add(u, key, ReminderType.Supplier, label, sub, 0, false);
                    }
                }
            }

            // ---- campaigns launching soon with work due after the launch date
            foreach (var c in input.Campaigns)
            {
                if (c.Status == "Completed" || !c.LaunchDate.HasValue) continue;
                var launch = c.LaunchDate.Value.Date;
                var daysTo = (int)(launch - today).TotalDays;
                if (daysTo < 0 || daysTo > LaunchWarnDays) continue;

                var linked = new HashSet<int>(input.Links.Where(l => l.CampaignId == c.Id).Select(l => l.WorkItemId));
                var late = input.Items
                    .Where(i => linked.Contains(i.Id) && i.Stage != "Completed" && i.Stage != "Withdrawn" && LocalDay(i.DueDate) > launch)
                    .OrderBy(i => i.DueDate)
                    .ToList();
                if (late.Count == 0) continue;

                var refs = string.Join(", ", late.Take(3).Select(i => string.IsNullOrWhiteSpace(i.ReferenceCode) ? i.Title : i.ReferenceCode));
                if (late.Count > 3) refs += " and " + (late.Count - 3) + " more";
                var title = c.Name + " launches " + DayText(launch, today);
                var sub = Plural(late.Count, "item is", "items are") + " due after the launch date: " + refs + ".";
                var launchKey = c.Id + ":" + launch.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

                var recipients = input.Users
                    .Where(u => u.WorkspaceId == c.WorkspaceId && u.Role != FvRoles.Supplier
                                && (u.Role == FvRoles.BrandLead || FvAuth.SameName(c.CreatedBy, u.FullName)))
                    .ToList();
                foreach (var u in recipients)
                    TwoLevel(u, "launch7:" + launchKey, "launch2:" + launchKey, daysTo <= LaunchUrgentDays, ReminderType.Launch, title, sub, sub, 0);
            }

            return events;
        }
    }
}
