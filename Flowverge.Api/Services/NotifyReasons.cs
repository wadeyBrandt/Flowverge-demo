using System.Collections.Generic;
using Flowverge.Api.Models;

namespace Flowverge.Api.Services
{
    // Plain-English reasons for why a notification was not sent, saved on the message itself
    // so the Delivery status panel can show them.
    public static class FvNotifyReasons
    {
        public const string FirstRun = "First run after setup: noted for the record, nothing was sent.";

        // Why an event could not go out on ANY channel for this person.
        public static string WhyNothing(
            NotifyOptions options,
            AppUser user,
            NotificationPref pref,
            bool hasDevice,
            bool categoryOn,
            bool silent,
            bool allowPush)
        {
            if (silent) return FirstRun;
            if (!categoryOn) return "Switched off in their notification settings.";

            var parts = new List<string>();

            if (!pref.EmailOn) parts.Add("Email is switched off in their settings.");
            else if (!options.EmailConfigured) parts.Add("Email is not set up on the server.");
            else if (!options.EmailAllowed(user.Email)) parts.Add("Their address (" + user.Email + ") is not on the email allow-list.");

            if (allowPush)
            {
                if (!pref.PushOn) parts.Add("Push is switched off in their settings.");
                else if (!hasDevice) parts.Add("They have not turned on push on any device.");
            }

            return parts.Count == 0
                ? "No way to reach this person was available."
                : string.Join(" ", parts);
        }
    }
}
