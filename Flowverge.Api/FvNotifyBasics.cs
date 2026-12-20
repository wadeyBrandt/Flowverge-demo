using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WebPush;
using Flowverge.Api.Models;

namespace Flowverge.Api.Services
{
    // ------------------------------------------------------------------
    // Settings, all read from environment variables (Render > Environment).
    // Nothing here is secret in the code itself.
    // ------------------------------------------------------------------
    public sealed class NotifyOptions
    {
        // Email through Resend
        public string? ResendKey { get; init; }
        public string ResendUrl { get; init; } = "https://api.resend.com/emails";
        public string From { get; init; } = "Flowverge <onboarding@resend.dev>";

        // Who may receive email. Blank = nobody. "*" = everyone.
        // Otherwise a comma-separated list of addresses (liezle@example.com) and / or domains (@example.com).
        public string[] EmailAllow { get; init; } = Array.Empty<string>();
        public int DailyEmailCap { get; init; } = 80;

        // The public address of the site (used in email links). Render sets RENDER_EXTERNAL_URL automatically.
        public string? BaseUrl { get; init; }

        // Secret for the scheduled "run now" address (cron-job.org). Blank = that address is switched off.
        public string? CronKey { get; init; }

        // Push keys can be supplied here. If they are not, Flowverge creates a pair and keeps it in the database.
        public string? VapidPublic { get; init; }
        public string? VapidPrivate { get; init; }
        public string VapidSubject { get; init; } = "mailto:notifications@flowverge.co";

        // Extra push hosts (for testing only). Normal use leaves this empty.
        public string[] ExtraPushHosts { get; init; } = Array.Empty<string>();

        public bool EmailConfigured => !string.IsNullOrWhiteSpace(ResendKey);
        public bool AllowAllEmail => EmailAllow.Contains("*");

        private static string? Env(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static string[] List(string? text)
        {
            return (text ?? string.Empty)
                .Split(new[] { ',', ';', ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => x.ToLowerInvariant())
                .Distinct()
                .ToArray();
        }

        public static NotifyOptions FromEnvironment()
        {
            string? baseUrl = Env("PUBLIC_BASE_URL") ?? Env("RENDER_EXTERNAL_URL");
            if (baseUrl != null)
            {
                baseUrl = baseUrl.TrimEnd('/');
                if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed)
                    || !(parsed.Scheme == Uri.UriSchemeHttps || parsed.IsLoopback))
                {
                    baseUrl = null;   // never put an insecure address in an email link
                }
            }

            var cap = 80;
            var capText = Env("NOTIFY_EMAIL_DAILY_CAP");
            if (capText != null && int.TryParse(capText, out var parsedCap) && parsedCap > 0) cap = parsedCap;

            var subject = Env("VAPID_SUBJECT")
                ?? ((baseUrl != null && baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    ? baseUrl
                    : "mailto:notifications@flowverge.co");

            return new NotifyOptions
            {
                ResendKey = Env("RESEND_API_KEY"),
                ResendUrl = Env("RESEND_API_URL") ?? "https://api.resend.com/emails",
                From = Env("EMAIL_FROM") ?? "Flowverge <onboarding@resend.dev>",
                EmailAllow = List(Env("NOTIFY_EMAIL_ALLOW")),
                DailyEmailCap = cap,
                BaseUrl = baseUrl,
                CronKey = Env("NOTIFY_CRON_KEY"),
                VapidPublic = Env("VAPID_PUBLIC_KEY"),
                VapidPrivate = Env("VAPID_PRIVATE_KEY"),
                VapidSubject = subject,
                ExtraPushHosts = List(Env("PUSH_EXTRA_HOSTS"))
            };
        }

        public bool EmailAllowed(string? email)
        {
            if (string.IsNullOrWhiteSpace(email)) return false;
            var e = email.Trim().ToLowerInvariant();
            if (!e.Contains('@')) return false;
            if (AllowAllEmail) return true;
            foreach (var entry in EmailAllow)
            {
                if (entry.StartsWith("@", StringComparison.Ordinal))
                {
                    if (e.EndsWith(entry, StringComparison.Ordinal)) return true;
                }
                else if (entry == e)
                {
                    return true;
                }
            }
            return false;
        }

        // Only the push services run by the browser makers are accepted. This stops anyone from
        // registering an address that points somewhere else and having the server call it.
        public bool PushHostAllowed(string endpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)) return false;
            var host = uri.Host.ToLowerInvariant();
            if (ExtraPushHosts.Contains(host)) return true;
            if (uri.Scheme != Uri.UriSchemeHttps) return false;

            var suffixes = new[]
            {
                ".googleapis.com",                 // Chrome, Edge, Brave, Android (FCM)
                ".push.services.mozilla.com",      // Firefox
                ".push.apple.com",                 // Safari / iPhone Home Screen apps
                ".notify.windows.com"              // Edge on Windows
            };
            return suffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal));
        }
    }

    // ------------------------------------------------------------------
    // Email through Resend's HTTP API (no extra package needed)
    // ------------------------------------------------------------------
    public sealed class ResendEmailSender
    {
        private readonly HttpClient _http;
        private readonly NotifyOptions _o;

        public ResendEmailSender(HttpClient http, NotifyOptions options)
        {
            _http = http;
            _o = options;
        }

        // Retry = true when trying again later might work (a Resend outage, a rate limit, no network).
        public async Task<(bool Ok, bool Retry, string Error)> SendAsync(
            string to, string subject, string html, string text, CancellationToken ct)
        {
            if (!_o.EmailConfigured)
                return (false, false, "Email is not set up on the server (RESEND_API_KEY is missing).");

            var payload = new Dictionary<string, object?>
            {
                ["from"] = _o.From,
                ["to"] = new[] { to },
                ["subject"] = (subject ?? string.Empty).Replace("\r", " ").Replace("\n", " "),
                ["html"] = html,
                ["text"] = text
            };

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _o.ResendUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _o.ResendKey);
                request.Headers.UserAgent.ParseAdd("Flowverge/1.0");
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var response = await _http.SendAsync(request, ct);
                if (response.IsSuccessStatusCode) return (true, false, string.Empty);

                var body = await response.Content.ReadAsStringAsync(ct);
                var code = (int)response.StatusCode;
                var retry = code >= 500 || code == 429;
                return (false, retry, "Resend said " + code + ": " + Clip(body, 240));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (false, true, "Could not reach Resend: " + Clip(ex.Message, 200));
            }
        }

        private static string Clip(string? s, int n)
        {
            var t = (s ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length > n ? t.Substring(0, n) + "..." : t;
        }
    }

    // ------------------------------------------------------------------
    // Push alerts to a phone or browser (the Web Push standard with VAPID keys)
    // ------------------------------------------------------------------
    public sealed class WebPushSender
    {
        private static readonly WebPushClient Client = new WebPushClient();

        // Gone = the browser says this device no longer exists, so it should be forgotten.
        public async Task<(bool Ok, bool Gone, string Error)> SendAsync(
            PushDevice device, string payloadJson, string publicKey, string privateKey, string subject)
        {
            try
            {
                var subscription = new WebPush.PushSubscription(device.Endpoint, device.P256dh, device.Auth);
                var vapid = new VapidDetails(subject, publicKey, privateKey);
                await Client.SendNotificationAsync(subscription, payloadJson, vapid);
                return (true, false, string.Empty);
            }
            catch (WebPushException ex)
            {
                var code = (int)ex.StatusCode;
                return (false, code == 404 || code == 410, "The push service said " + code + ".");
            }
            catch (Exception ex)
            {
                var message = ex.Message ?? string.Empty;
                return (false, false, message.Length > 200 ? message.Substring(0, 200) : message);
            }
        }

        public static (string Public, string Private) NewKeys()
        {
            var keys = VapidHelper.GenerateVapidKeys();
            return (keys.PublicKey, keys.PrivateKey);
        }
    }

    // ------------------------------------------------------------------
    // The look of the emails
    // ------------------------------------------------------------------
    public static class FvMail
    {
        public static string Enc(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

        public static string Page(
            string heading,
            string intro,
            IEnumerable<(string Title, string Sub)> rows,
            string? buttonText,
            string? url,
            string footer)
        {
            var sb = new StringBuilder();
            sb.Append("<!doctype html><html><body style=\"margin:0;padding:0;background:#EEF3F8;font-family:'Segoe UI',Arial,sans-serif;color:#0B2230;\">");
            sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#EEF3F8;padding:24px 12px;\"><tr><td align=\"center\">");
            sb.Append("<table role=\"presentation\" width=\"560\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:560px;width:100%;background:#FFFFFF;border-radius:14px;overflow:hidden;\">");
            sb.Append("<tr><td style=\"background:#08212F;padding:18px 24px;color:#FFFFFF;font-size:20px;font-weight:800;letter-spacing:-0.01em;\">Flowverge</td></tr>");
            sb.Append("<tr><td style=\"padding:24px;\">");
            sb.Append("<h1 style=\"margin:0 0 10px;font-size:20px;line-height:1.3;\">").Append(Enc(heading)).Append("</h1>");
            if (!string.IsNullOrWhiteSpace(intro))
                sb.Append("<p style=\"margin:0 0 16px;font-size:14.5px;line-height:1.5;color:#3C5368;\">").Append(Enc(intro)).Append("</p>");

            foreach (var row in rows)
            {
                sb.Append("<div style=\"border:1px solid #E1E8EF;border-left:4px solid #26B4D7;border-radius:8px;padding:10px 12px;margin:0 0 8px;\">");
                sb.Append("<div style=\"font-weight:700;font-size:14px;\">").Append(Enc(row.Title)).Append("</div>");
                if (!string.IsNullOrWhiteSpace(row.Sub))
                    sb.Append("<div style=\"font-size:13px;color:#566B7C;margin-top:2px;\">").Append(Enc(row.Sub)).Append("</div>");
                sb.Append("</div>");
            }

            if (!string.IsNullOrWhiteSpace(buttonText) && !string.IsNullOrWhiteSpace(url))
            {
                sb.Append("<p style=\"margin:18px 0 4px;\"><a href=\"").Append(Enc(url)).Append("\" style=\"display:inline-block;background:#26B4D7;color:#04202D;text-decoration:none;font-weight:700;font-size:14px;padding:11px 20px;border-radius:10px;\">")
                  .Append(Enc(buttonText)).Append("</a></p>");
            }

            sb.Append("</td></tr><tr><td style=\"padding:14px 24px;background:#F6F9FC;font-size:12px;line-height:1.5;color:#7A8FA0;\">")
              .Append(Enc(footer)).Append("</td></tr></table></td></tr></table></body></html>");
            return sb.ToString();
        }

        public static string Text(string heading, string intro, IEnumerable<(string Title, string Sub)> rows, string? url)
        {
            var sb = new StringBuilder();
            sb.AppendLine(heading);
            if (!string.IsNullOrWhiteSpace(intro)) sb.AppendLine().AppendLine(intro);
            foreach (var row in rows)
            {
                sb.AppendLine().AppendLine("- " + row.Title);
                if (!string.IsNullOrWhiteSpace(row.Sub)) sb.AppendLine("  " + row.Sub);
            }
            if (!string.IsNullOrWhiteSpace(url)) sb.AppendLine().AppendLine(url);
            return sb.ToString();
        }
    }
}
