using System;
using System.Collections.Generic;
using Flowverge.Api.Models;

namespace Flowverge.Api.Security
{
    // The rules for rework. No database code in here, so it is easy to read and to test.
    //
    //   A revision round is counted each time work was sent back:
    //     * an approver pressed Request Changes (one entry in the Activity Log), or
    //     * a proof version was sent back for changes (a proof round that was decided but not approved).
    //
    //   Estimated cost of rework = rounds x hours per round x rate per hour.
    //   It is an ESTIMATE of the internal time spent, in rand excluding VAT, using assumptions each
    //   organisation can change. It is not an invoice and it is not added to the request's recorded cost.
    //
    //   Who sees it follows the budget rules: Site Admin, Brand Lead and CMO see every request in their
    //   organisation, Marketing Ops sees their own requests, Legal and suppliers see nothing.
    public static class FvRework
    {
        public const decimal DefaultHours = 3m;
        public const decimal DefaultRate = 450m;
        public const decimal MinHours = 0.25m;
        public const decimal MaxHours = 100m;
        public const decimal MinRate = 1m;
        public const decimal MaxRate = 100000m;
        public const int RecentDays = 30;

        public static bool ValidHours(decimal hours) { return hours >= MinHours && hours <= MaxHours; }

        public static bool ValidRate(decimal rate) { return rate >= MinRate && rate <= MaxRate; }

        public static decimal Hours(int rounds, decimal hoursPerRound)
        {
            return Math.Round(rounds * hoursPerRound, 2, MidpointRounding.AwayFromZero);
        }

        public static decimal Cost(int rounds, decimal hoursPerRound, decimal hourlyRate)
        {
            return FvBudget.Round(rounds * hoursPerRound * hourlyRate);
        }

        public sealed record ItemRounds(int Approval, int Proof, int Recent, DateTime? Last)
        {
            public int Total { get { return Approval + Proof; } }
        }

        // Adds up the revision rounds of one request. The dates only decide how many fall in the recent window.
        public static ItemRounds Count(IEnumerable<DateTime> approvalAt, IEnumerable<DateTime> proofAt, DateTime nowUtc)
        {
            var cutoff = nowUtc.AddDays(-RecentDays);
            int approval = 0, proof = 0, recent = 0;
            DateTime? last = null;

            foreach (var at in approvalAt)
            {
                approval++;
                if (at >= cutoff) recent++;
                if (!last.HasValue || at > last.Value) last = at;
            }
            foreach (var at in proofAt)
            {
                proof++;
                if (at >= cutoff) recent++;
                if (!last.HasValue || at > last.Value) last = at;
            }
            return new ItemRounds(approval, proof, recent, last);
        }
    }
}
