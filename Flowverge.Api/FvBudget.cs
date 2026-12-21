using System;
using System.Collections.Generic;
using System.Globalization;
using Flowverge.Api.Models;

namespace Flowverge.Api.Security
{
    // The rules for money in Flowverge. No database code in here, so it is easy to read and to test.
    //   * Every amount is in rand and EXCLUDES VAT. A VAT-registered business claims VAT back, so the
    //     excluding-VAT figure is the real cost, and supplier quotes are normally given that way.
    //   * Who sees amounts: Site Admin, Brand Lead and CMO see every request in their organisation.
    //     Marketing Ops sees only requests they own. Legal and suppliers never see amounts.
    //   * Who records actual costs and campaign budgets: Site Admin, Brand Lead and CMO.
    public static class FvBudget
    {
        public const decimal MaxAmount = 1_000_000_000m;
        public const decimal WatchShare = 0.8m;      // amber once 80% of a campaign budget is used or forecast

        // South Africa's standard VAT rate is 15%. It can be changed with the VAT_RATE setting on Render
        // (write 15 or 0.15). It is only used to SHOW the amount including VAT. Nothing is stored with VAT.
        public static decimal VatRate
        {
            get
            {
                var raw = Environment.GetEnvironmentVariable("VAT_RATE");
                if (!string.IsNullOrWhiteSpace(raw)
                    && decimal.TryParse(raw.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var r)
                    && r > 0)
                {
                    if (r >= 1m && r <= 50m) return r / 100m;
                    if (r < 1m) return r;
                }
                return 0.15m;
            }
        }

        public static bool IsMoneyRole(string? role)
        {
            return role == FvRoles.SiteAdmin || role == FvRoles.BrandLead || role == FvRoles.Executive || role == FvRoles.MarketingOps;
        }

        public static bool SeesCampaignMoney(string? role)
        {
            return role == FvRoles.SiteAdmin || role == FvRoles.BrandLead || role == FvRoles.Executive;
        }

        public static bool CanEdit(string? role)
        {
            return role == FvRoles.SiteAdmin || role == FvRoles.BrandLead || role == FvRoles.Executive;
        }

        public static bool CanSeeAmounts(FvUser me, WorkItem? item)
        {
            if (item == null) return false;
            if (me.Role == FvRoles.SiteAdmin) return true;
            if (me.Role == FvRoles.BrandLead || me.Role == FvRoles.Executive) return item.WorkspaceId == me.WorkspaceId;
            if (me.Role == FvRoles.MarketingOps)
                return item.WorkspaceId == me.WorkspaceId && FvAuth.SameName(item.OwnerName, me.FullName);
            return false;
        }

        public static decimal? Variance(decimal? planned, decimal? actual)
        {
            if (planned.HasValue && actual.HasValue) return actual.Value - planned.Value;
            return null;
        }

        public static bool IsOver(decimal? planned, decimal? actual)
        {
            return planned.HasValue && actual.HasValue && actual.Value > planned.Value;
        }

        public static decimal Round(decimal amount)
        {
            return Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        }

        // "R45 000" (a non-breaking space between the thousands) and "R1 234.50"
        public static string Rand(decimal amount)
        {
            var rounded = Round(amount);
            var format = rounded % 1m == 0m ? "#,0" : "#,0.00";
            return "R" + rounded.ToString(format, CultureInfo.InvariantCulture).Replace(',', '\u00A0');
        }

        // What one campaign adds up to. Forecast = the actual cost where it is known, otherwise the planned budget.
        public sealed record CampaignTotals(decimal? Budget, decimal Planned, decimal Actual, decimal Forecast, int Items, int Unpriced, int OverItems)
        {
            public decimal? Remaining
            {
                get { return Budget.HasValue ? Budget.Value - Forecast : (decimal?)null; }
            }

            // none = no campaign budget set, ok, watch = 80% or more, over = the forecast is above the budget
            public string Health
            {
                get
                {
                    if (!Budget.HasValue || Budget.Value <= 0m) return "none";
                    if (Forecast > Budget.Value) return "over";
                    if (Forecast >= Budget.Value * WatchShare) return "watch";
                    return "ok";
                }
            }
        }

        public static CampaignTotals Totals(decimal? budget, IEnumerable<(decimal? Planned, decimal? Actual)> lines)
        {
            decimal planned = 0m, actual = 0m, forecast = 0m;
            int items = 0, unpriced = 0, over = 0;
            foreach (var line in lines)
            {
                items++;
                if (line.Planned.HasValue) planned += line.Planned.Value;
                if (line.Actual.HasValue) actual += line.Actual.Value;

                var expected = line.Actual ?? line.Planned;
                if (expected.HasValue) forecast += expected.Value; else unpriced++;

                if (IsOver(line.Planned, line.Actual)) over++;
            }
            return new CampaignTotals(budget, planned, actual, forecast, items, unpriced, over);
        }
    }
}
