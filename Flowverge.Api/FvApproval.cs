using System;
using System.Collections.Generic;
using System.Linq;
using Flowverge.Api.Models;

namespace Flowverge.Api.Security
{
    // The rule engine: decides which approval route a NEW request gets.
    // Kept free of database code so the logic is easy to read and to test.
    public static class FvApproval
    {
        // Legal / Compliance is a new approver role. It is defined here, so FvAuth.cs does not need to change.
        public const string LegalRole = "Legal";
        public const string LegalLabel = "Legal / Compliance";

        public static readonly string[] StepRoles = { FvRoles.BrandLead, FvRoles.Executive, LegalRole };
        public const int MaxSteps = 4;
        public const int MaxRulesPerWorkspace = 25;

        public static string Label(string role)
        {
            switch (role)
            {
                case FvRoles.BrandLead: return "Brand Lead";
                case FvRoles.Executive: return "CMO / Executive";
                case LegalRole: return LegalLabel;
                default: return role;
            }
        }

        // "BrandLead|Executive" -> ["BrandLead", "Executive"]
        public static string[] Split(string? text)
        {
            return (text ?? string.Empty)
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        // The details a rule is tested against
        public sealed record RuleInput(string? Channel, decimal? Budget, string? SupplierName, string? Text, int DueInDays);

        public static bool IsExternalSupplier(string? name)
        {
            var s = (name ?? string.Empty).Trim().ToLowerInvariant();
            return s.Length > 0 && !s.Contains("internal");
        }

        // Every condition that is filled in has to match. A condition left empty is ignored.
        public static bool Matches(ApprovalRule rule, RuleInput input)
        {
            if (!rule.IsActive) return false;
            if (Split(rule.Steps).Length == 0) return false;      // a rule with no steps decides nothing

            if (rule.MinBudget.HasValue)
            {
                // A rule about money cannot match a request that has no budget
                if (!input.Budget.HasValue || input.Budget.Value < rule.MinBudget.Value) return false;
            }

            var categories = Split(rule.Categories);
            if (categories.Length > 0)
            {
                var channel = (input.Channel ?? string.Empty).Trim();
                if (!categories.Any(c => string.Equals(c, channel, StringComparison.OrdinalIgnoreCase))) return false;
            }

            var external = IsExternalSupplier(input.SupplierName);
            if (rule.SupplierMode == "External" && !external) return false;
            if (rule.SupplierMode == "Internal" && external) return false;

            var words = Split(rule.Keywords);
            if (words.Length > 0)
            {
                var text = input.Text ?? string.Empty;
                if (!words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase))) return false;
            }

            if (rule.MaxDueDays.HasValue && input.DueInDays > rule.MaxDueDays.Value) return false;

            return true;
        }

        // First matching rule wins (lowest Priority first)
        public static ApprovalRule? Match(IEnumerable<ApprovalRule> rules, RuleInput input)
        {
            return rules
                .OrderBy(r => r.Priority)
                .ThenBy(r => r.Id)
                .FirstOrDefault(r => Matches(r, input));
        }
    }
}
