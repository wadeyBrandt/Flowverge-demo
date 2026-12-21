using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Flowverge.Api.Data;
using Flowverge.Api.Models;
using Flowverge.Api.Security;
using Flowverge.Api.Services;

namespace Flowverge.Api.Controllers
{
    [ApiController]
    [Route("api/v1/notify")]
    public class NotifyController : ControllerBase
    {
        private const int MaxDevicesPerPerson = 10;

        private readonly FlowvergeDbContext _db;
        private readonly NotifyOptions _o;
        private readonly NotifyService _n;

        public NotifyController(FlowvergeDbContext db, NotifyOptions options, NotifyService service)
        {
            _db = db;
            _o = options;
            _n = service;
        }

        private FvUser Me => FvAuth.Current(HttpContext)!;

        private async Task<AppUser?> MeRowAsync()
        {
            var id = Me.Id;
            return await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        }

        private static object Shape(NotificationPref p)
        {
            return new { emailOn = p.EmailOn, pushOn = p.PushOn, waiting = p.Waiting, decisions = p.Decisions, digest = p.Digest };
        }

        // ------------------------------------------------------------------
        // What this person can switch on
        // ------------------------------------------------------------------
        [HttpGet("config")]
        [FvAuthorize]
        public async Task<IActionResult> GetConfig()
        {
            var me = Me;
            var keys = await _n.GetVapidAsync(HttpContext.RequestAborted);
            var devices = await _db.PushDevices.CountAsync(d => d.UserId == me.Id);
            var pref = await _db.NotificationPrefs.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == me.Id)
                       ?? new NotificationPref { UserId = me.Id };

            return Ok(new
            {
                emailConfigured = _o.EmailConfigured,
                emailAllowed = _o.EmailAllowed(me.Email),
                email = me.Email,
                pushKey = keys.Pub,
                devices,
                isAdmin = me.Role == FvRoles.SiteAdmin,
                digestTime = "07:30",
                prefs = Shape(pref)
            });
        }

        public record PrefDto(bool? EmailOn, bool? PushOn, bool? Waiting, bool? Decisions, bool? Digest);

        [HttpPut("prefs")]
        [FvAuthorize]
        public async Task<IActionResult> SavePrefs([FromBody] PrefDto dto)
        {
            var me = Me;
            var pref = await _db.NotificationPrefs.FirstOrDefaultAsync(p => p.UserId == me.Id);
            if (pref == null)
            {
                pref = new NotificationPref { UserId = me.Id };
                _db.NotificationPrefs.Add(pref);
            }
            if (dto.EmailOn.HasValue) pref.EmailOn = dto.EmailOn.Value;
            if (dto.PushOn.HasValue) pref.PushOn = dto.PushOn.Value;
            if (dto.Waiting.HasValue) pref.Waiting = dto.Waiting.Value;
            if (dto.Decisions.HasValue) pref.Decisions = dto.Decisions.Value;
            if (dto.Digest.HasValue) pref.Digest = dto.Digest.Value;
            pref.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return Ok(Shape(pref));
        }

        // ------------------------------------------------------------------
        // Devices (a phone or browser that agreed to receive push alerts)
        // ------------------------------------------------------------------
        public record SubscribeDto(string? Endpoint, string? P256dh, string? Auth, string? UserAgent);

        [HttpPost("subscribe")]
        [FvAuthorize]
        public async Task<IActionResult> Subscribe([FromBody] SubscribeDto dto)
        {
            var endpoint = (dto.Endpoint ?? string.Empty).Trim();
            var p256dh = (dto.P256dh ?? string.Empty).Trim();
            var auth = (dto.Auth ?? string.Empty).Trim();
            if (endpoint.Length == 0 || endpoint.Length > 1000 || p256dh.Length == 0 || p256dh.Length > 200 || auth.Length == 0 || auth.Length > 100)
                return BadRequest(new { message = "That device could not be registered." });
            if (!_o.PushHostAllowed(endpoint))
                return BadRequest(new { message = "This browser's push service is not supported yet." });

            var me = Me;
            var existing = await _db.PushDevices.FirstOrDefaultAsync(d => d.Endpoint == endpoint);
            if (existing == null)
            {
                _db.PushDevices.Add(new PushDevice
                {
                    UserId = me.Id,
                    Endpoint = endpoint,
                    P256dh = p256dh,
                    Auth = auth,
                    UserAgent = FvAuth.Clip(dto.UserAgent, 200),
                    CreatedAt = DateTime.UtcNow
                });
            }
            else
            {
                // The same browser can be used by someone else later: the device follows whoever is signed in
                existing.UserId = me.Id;
                existing.P256dh = p256dh;
                existing.Auth = auth;
                existing.UserAgent = FvAuth.Clip(dto.UserAgent, 200);
            }
            await _db.SaveChangesAsync();

            var mine = await _db.PushDevices.Where(d => d.UserId == me.Id).OrderBy(d => d.CreatedAt).ToListAsync();
            if (mine.Count > MaxDevicesPerPerson)
            {
                _db.PushDevices.RemoveRange(mine.Take(mine.Count - MaxDevicesPerPerson));
                await _db.SaveChangesAsync();
                mine = await _db.PushDevices.Where(d => d.UserId == me.Id).ToListAsync();
            }

            // Turning notifications on for a device means push is wanted
            var pref = await _db.NotificationPrefs.FirstOrDefaultAsync(p => p.UserId == me.Id);
            if (pref != null && !pref.PushOn)
            {
                pref.PushOn = true;
                pref.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }
            return Ok(new { devices = mine.Count });
        }

        public record UnsubscribeDto(string? Endpoint);

        [HttpPost("unsubscribe")]
        [FvAuthorize]
        public async Task<IActionResult> Unsubscribe([FromBody] UnsubscribeDto dto)
        {
            var endpoint = (dto.Endpoint ?? string.Empty).Trim();
            var me = Me;
            var rows = await _db.PushDevices.Where(d => d.UserId == me.Id && d.Endpoint == endpoint).ToListAsync();
            if (rows.Count > 0)
            {
                _db.PushDevices.RemoveRange(rows);
                await _db.SaveChangesAsync();
            }
            var left = await _db.PushDevices.CountAsync(d => d.UserId == me.Id);
            return Ok(new { devices = left });
        }

        // ------------------------------------------------------------------
        // "Send me a test"
        // ------------------------------------------------------------------
        [HttpPost("test")]
        [FvAuthorize]
        public async Task<IActionResult> Test()
        {
            var user = await MeRowAsync();
            if (user == null) return Unauthorized(new { message = "Please sign in again." });
            var result = await _n.SendTestAsync(user, HttpContext.RequestAborted);
            return Ok(new { email = result.Email, push = result.Push });
        }

        [HttpPost("test-digest")]
        [FvAuthorize]
        public async Task<IActionResult> TestDigest()
        {
            var user = await MeRowAsync();
            if (user == null) return Unauthorized(new { message = "Please sign in again." });
            var result = await _n.SendDigestNowAsync(user, HttpContext.RequestAborted);
            return Ok(new { sent = result.Any, message = result.Message });
        }

        // ------------------------------------------------------------------
        // Site Admin: is it working, and what happened to the last messages?
        // ------------------------------------------------------------------
        private static string KindLabel(string kind)
        {
            switch (kind)
            {
                case "wait": return "Waiting for approval";
                case "supplier": return "Work handed to supplier";
                case "decision": return "Update on a request";
                case "withdrawn": return "Request withdrawn";
                case "digest": return "Morning summary";
                case "reminder": return "Due-date reminder";
                case "reset": return "Password reset";
                case "test": return "Test";
                case "budget": return "Budget alert";
                default: return kind;
            }
        }

        // Groups the raw error text into a short code, so it can be explained in plain words
        private static string Classify(string? error)
        {
            var e = (error ?? string.Empty).ToLowerInvariant();
            if (e.Length == 0) return "none";
            if (e.StartsWith("first run", StringComparison.Ordinal)) return "firstrun";
            if (e.Contains("allow-list") || e.Contains("allowed list")) return "allowlist";
            if (e.Contains("resend_api_key") || e.Contains("not set up on the server")) return "noemailsetup";
            if (e.Contains("switched off")) return "off";
            if (e.Contains("every device had been removed")) return "devicesgone";
            if (e.Contains("no device") || e.Contains("not turned on push")) return "nodevice";
            if (e.Contains("resend said 401")) return "resend401";
            if (e.Contains("resend said 403")) return "resend403";
            if (e.Contains("resend said 422")) return "resend422";
            if (e.Contains("resend said 429")) return "resend429";
            if (e.Contains("resend said 5")) return "resend5xx";
            if (e.Contains("could not reach resend")) return "resendnet";
            if (e.Contains("push service said")) return "pushrefused";
            if (e.Contains("no longer exists")) return "nouser";
            return "other";
        }

        private static (string Reason, string Hint) Describe(string code, string status, string error)
        {
            switch (code)
            {
                case "allowlist":
                    return ("Not sent: this email address is not on the allow-list.",
                        "Add the address to NOTIFY_EMAIL_ALLOW in Render (separate addresses with commas), then press Retry. Ask the person first.");
                case "noemailsetup":
                    return ("Not sent: email is not set up on the server.", "Add RESEND_API_KEY in Render, then press Retry.");
                case "off":
                    return ("Not sent: the person switched this off in their notification settings.", "That is their choice. Nothing to fix.");
                case "nodevice":
                    return ("Not sent as a push alert: no device is registered for this person.",
                        "Ask them to open Notification settings and press Turn on for this device.");
                case "devicesgone":
                    return ("Not sent: their browser had removed every registered device.", "Ask them to turn push on again.");
                case "resend401":
                    return ("Resend did not accept the API key.", "Check RESEND_API_KEY in Render.");
                case "resend403":
                    return ("Resend refused to send it.",
                        "While you send from Resend's test address, it only delivers to your own Resend email. Verify a domain in Resend and set EMAIL_FROM to an address on it.");
                case "resend422":
                    return ("Resend rejected the message.", "The sender or the person's address may not be valid. Check EMAIL_FROM and the person's email.");
                case "resend429":
                    return ("Resend's sending limit was reached.", "It resets at midnight UTC, or upgrade the Resend plan.");
                case "resend5xx":
                    return ("Resend had a problem on its side.", "Flowverge tries up to 3 times. Press Retry in a few minutes.");
                case "resendnet":
                    return ("Flowverge could not connect to Resend.", "Usually temporary. Press Retry in a few minutes.");
                case "pushrefused":
                    return ("The browser's push service refused it.", "The device may be offline or its registration may have expired. Ask them to turn push off and on again.");
                case "nouser":
                    return ("The person no longer exists.", string.Empty);
                case "firstrun":
                    return ("Recorded when notifications were first switched on. Nothing was sent.", "Expected. Nothing to do.");
                case "none":
                    if (status == "Sent") return (string.Empty, string.Empty);
                    if (status == "Skipped")
                        return ("No reason was saved for this one. It was skipped before reasons were being recorded.",
                            "Press Retry to check it again with today's settings, or ignore it if it is old.");
                    return ("It was not sent.", string.Empty);
                default:
                    return (error, string.Empty);
            }
        }

        private static bool CanRetry(string kind, string channel, string status, string code)
        {
            if (kind == "reset") return false;
            if (status == "Failed") return true;
            if (status != "Skipped") return false;
            if (code == "off" || code == "nouser") return false;
            if (channel == "None") return (kind == "wait" || kind == "supplier") && code != "firstrun";
            return true;   // an email or push message that was skipped at delivery time
        }

        [HttpGet("status")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> Status([FromQuery] string? filter = null, [FromQuery] int limit = 40)
        {
            var f = (filter ?? "all").Trim().ToLowerInvariant();
            if (f != "sent" && f != "failed" && f != "skipped" && f != "pending") f = "all";
            if (limit < 10) limit = 10;
            if (limit > 200) limit = 200;

            IQueryable<NotificationOutbox> query = _db.NotificationOutboxes.AsNoTracking();
            if (f == "sent") query = query.Where(o => o.Status == "Sent");
            else if (f == "failed") query = query.Where(o => o.Status == "Failed");
            else if (f == "skipped") query = query.Where(o => o.Status == "Skipped");
            else if (f == "pending") query = query.Where(o => o.Status == "Pending");

            var rows = await query
                .OrderByDescending(o => o.Id)
                .Take(limit)
                .Select(o => new { o.Id, o.UserId, o.Kind, o.Channel, o.Status, o.Attempts, o.Error, o.Title, o.CreatedAt, o.SentAt })
                .ToListAsync();

            var ids = rows.Select(r => r.UserId).Distinct().ToList();
            var people = await _db.Users.AsNoTracking()
                .Where(u => ids.Contains(u.Id))
                .Select(u => new { u.Id, u.FullName, u.Email })
                .ToDictionaryAsync(u => u.Id);

            var list = rows.Select(r =>
            {
                people.TryGetValue(r.UserId, out var p);
                var code = Classify(r.Error);
                var d = Describe(code, r.Status, r.Error);
                var reason = d.Reason;
                var hint = d.Hint;
                if (r.Status == "Sent")
                {
                    reason = string.Empty;
                    hint = string.Empty;
                }
                else if (r.Status == "Pending")
                {
                    reason = string.IsNullOrEmpty(r.Error) ? "Waiting to be sent. The next run picks it up." : "Could not send yet, it will try again. " + d.Reason;
                }
                return new
                {
                    r.Id,
                    r.Kind,
                    kindLabel = KindLabel(r.Kind),
                    r.Channel,
                    r.Status,
                    r.Attempts,
                    r.Error,
                    r.Title,
                    r.CreatedAt,
                    r.SentAt,
                    person = p == null ? "Unknown" : p.FullName,
                    email = p == null ? string.Empty : p.Email,
                    reason,
                    hint,
                    canRetry = CanRetry(r.Kind, r.Channel, r.Status, code)
                };
            }).ToList();

            // The last 7 days at a glance, and the most common reasons things were skipped
            var since = DateTime.UtcNow.AddDays(-7);
            var week = await _db.NotificationOutboxes.AsNoTracking()
                .Where(o => o.CreatedAt >= since)
                .Select(o => new { o.Status, o.Error })
                .ToListAsync();

            var skippedSummary = week
                .Where(x => x.Status == "Skipped")
                .Select(x => Classify(x.Error))
                .Where(code => code != "firstrun" && code != "off" && code != "none")
                .GroupBy(code => code)
                .OrderByDescending(g => g.Count())
                .Take(3)
                .Select(g =>
                {
                    var d = Describe(g.Key, "Skipped", string.Empty);
                    return new { code = g.Key, count = g.Count(), reason = d.Reason, hint = d.Hint };
                })
                .ToList();

            var pendingAll = await _db.NotificationOutboxes.CountAsync(o => o.Status == "Pending");
            var failedAll = await _db.NotificationOutboxes.CountAsync(o => o.Status == "Failed");
            var startOfDay = DateTime.UtcNow.Date;
            var sentToday = await _db.NotificationOutboxes.CountAsync(o => o.Status == "Sent" && o.SentAt >= startOfDay);
            var devices = await _db.PushDevices.CountAsync();

            return Ok(new
            {
                emailConfigured = _o.EmailConfigured,
                sender = _o.From,
                emailAllow = _o.EmailAllow,
                dailyCap = _o.DailyEmailCap,
                baseUrl = _o.BaseUrl,
                cronConfigured = !string.IsNullOrEmpty(_o.CronKey),
                devices,
                pending = pendingAll,
                failed = failedAll,
                sentToday,
                filter = f,
                limit,
                week = new
                {
                    sent = week.Count(x => x.Status == "Sent"),
                    failed = week.Count(x => x.Status == "Failed"),
                    skipped = week.Count(x => x.Status == "Skipped"),
                    pending = week.Count(x => x.Status == "Pending")
                },
                skippedSummary,
                rows = list,
                recent = list
            });
        }

        // Try a failed or skipped message again, straight away
        [HttpPost("retry/{id:int}")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> Retry(int id)
        {
            var ct = HttpContext.RequestAborted;
            var row = await _db.NotificationOutboxes.FirstOrDefaultAsync(o => o.Id == id, ct);
            if (row == null) return NotFound(new { message = "That message was not found." });

            if (row.Status == "Sent" || row.Status == "Pending")
                return Conflict(new { message = "Nothing to retry: it was already sent or is waiting to be sent." });
            if (row.Kind == "reset")
                return Conflict(new { message = "Password reset emails are not retried, because the link may have expired. Ask the person to request a new one." });

            var code = Classify(row.Error);
            if (!CanRetry(row.Kind, row.Channel, row.Status, code))
                return Conflict(new { message = "This message cannot be retried. See the reason shown on it." });

            // A message that had no way to be sent is re-checked from scratch: it is removed, and the next run
            // works out again who should be told and how, using today's settings.
            if (row.Channel == "None")
            {
                var same = await _db.NotificationOutboxes
                    .Where(o => o.UserId == row.UserId && o.DedupeKey == row.DedupeKey && o.Channel == "None")
                    .ToListAsync(ct);
                _db.NotificationOutboxes.RemoveRange(same);
                await _db.SaveChangesAsync(ct);

                var run = await _n.RunOnceAsync(ct);
                return Ok(new { rechecked = true, busy = run.Busy, queued = run.Queued, sent = run.Sent, failed = run.Failed, skipped = run.Skipped });
            }

            row.Status = "Pending";
            row.Attempts = 0;
            row.Error = string.Empty;
            row.LastAttemptAt = null;
            await _db.SaveChangesAsync(ct);

            await _n.DeliverAsync(ct, row.UserId);

            var after = await _db.NotificationOutboxes.AsNoTracking()
                .Where(o => o.Id == id)
                .Select(o => new { o.Status, o.Error })
                .FirstOrDefaultAsync(ct);
            return Ok(new { rechecked = false, status = after == null ? "Unknown" : after.Status, error = after == null ? string.Empty : after.Error });
        }

        [HttpPost("run-now")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> RunNow()
        {
            var result = await _n.RunOnceAsync(HttpContext.RequestAborted);
            return Ok(result);
        }

        // ------------------------------------------------------------------
        // The scheduled address (cron-job.org calls it). It also wakes a sleeping server.
        // ------------------------------------------------------------------
        [HttpGet("run")]
        [HttpPost("run")]
        public async Task<IActionResult> Run([FromQuery] string? key)
        {
            if (string.IsNullOrEmpty(_o.CronKey)) return NotFound();

            var supplied = Request.Headers["X-Cron-Key"].ToString();
            if (string.IsNullOrEmpty(supplied)) supplied = key ?? string.Empty;

            var a = Encoding.UTF8.GetBytes(supplied);
            var b = Encoding.UTF8.GetBytes(_o.CronKey);
            if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
                return StatusCode(403, new { message = "That key is not right." });

            var result = await _n.RunOnceAsync(HttpContext.RequestAborted);
            return Ok(result);
        }
    }
}
