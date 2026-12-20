using System;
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
        [HttpGet("status")]
        [FvAuthorize(FvRoles.SiteAdmin)]
        public async Task<IActionResult> Status()
        {
            var rows = await _db.NotificationOutboxes.AsNoTracking()
                .Where(o => o.Channel != "None")
                .OrderByDescending(o => o.Id)
                .Take(25)
                .ToListAsync();
            var ids = rows.Select(r => r.UserId).Distinct().ToList();
            var names = await _db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName);

            var pending = await _db.NotificationOutboxes.CountAsync(o => o.Status == "Pending");
            var failed = await _db.NotificationOutboxes.CountAsync(o => o.Status == "Failed");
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
                pending,
                failed,
                sentToday,
                recent = rows.Select(r => new
                {
                    r.Id,
                    r.Kind,
                    r.Channel,
                    r.Status,
                    r.Attempts,
                    r.Error,
                    r.Title,
                    r.CreatedAt,
                    r.SentAt,
                    person = PersonName(names, r.UserId)
                }).ToList()
            });
        }

        private static string PersonName(System.Collections.Generic.Dictionary<int, string> names, int id)
        {
            return names.TryGetValue(id, out var name) ? name : "Unknown";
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
