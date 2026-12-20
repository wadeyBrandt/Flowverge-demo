using System;
using System.Collections.Concurrent;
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
    // "Forgot password": an email with a single-use link that works for 60 minutes.
    // It shares the /api/v1/auth address with AuthController but is a separate file, so AuthController is untouched.
    [ApiController]
    [Route("api/v1/auth")]
    public class PasswordResetController : ControllerBase
    {
        private const string SameReply = "If that email address is registered, a reset link is on its way. It works for 60 minutes.";

        private readonly FlowvergeDbContext _db;
        private readonly NotifyOptions _o;
        private readonly NotifyService _n;

        public PasswordResetController(FlowvergeDbContext db, NotifyOptions options, NotifyService service)
        {
            _db = db;
            _o = options;
            _n = service;
        }

        private string Address()
        {
            var forwarded = Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(forwarded)) return forwarded.Split(',')[0].Trim();
            return HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        }

        private static string Hash(string token)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        }

        private static string NewToken()
        {
            var bytes = RandomNumberGenerator.GetBytes(32);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        // A small in-memory limit, so this cannot be used to flood someone's inbox or to guess links.
        private static readonly ConcurrentDictionary<string, (int Count, DateTime Start)> Hits = new ConcurrentDictionary<string, (int Count, DateTime Start)>();

        private static bool Allow(string key, int max)
        {
            var now = DateTime.UtcNow;
            var entry = Hits.AddOrUpdate(
                key,
                _ => (1, now),
                (_, old) => now - old.Start > TimeSpan.FromMinutes(15) ? (1, now) : (old.Count + 1, old.Start));
            if (Hits.Count > 5000)
            {
                foreach (var pair in Hits.ToArray())
                {
                    if (now - pair.Value.Start > TimeSpan.FromMinutes(15)) Hits.TryRemove(pair.Key, out _);
                }
            }
            return entry.Count <= max;
        }

        public record ForgotDto(string? Email);

        // The reply is identical whether or not the address is registered, so it cannot be used to find out who has an account.
        [HttpPost("forgot-password")]
        public async Task<IActionResult> Forgot([FromBody] ForgotDto dto)
        {
            var email = (dto.Email ?? string.Empty).Trim().ToLowerInvariant();
            if (email.Length == 0 || email.Length > 200 || !email.Contains('@')) return Ok(new { message = SameReply });

            if (!Allow("f-ip:" + Address(), 20) || !Allow("f-em:" + email, 4)) return Ok(new { message = SameReply });

            if (string.IsNullOrEmpty(_o.BaseUrl) || !_o.EmailConfigured) return Ok(new { message = SameReply });

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == email);
            if (user == null || !_o.EmailAllowed(user.Email)) return Ok(new { message = SameReply });

            var now = DateTime.UtcNow;
            var older = await _db.PasswordResets.Where(r => r.UserId == user.Id && r.UsedAt == null).ToListAsync();
            foreach (var r in older) r.UsedAt = now;

            var token = NewToken();
            _db.PasswordResets.Add(new PasswordResetToken
            {
                UserId = user.Id,
                TokenHash = Hash(token),
                ExpiresAt = now.AddMinutes(60),
                CreatedAt = now
            });
            await _db.SaveChangesAsync();

            await _n.QueueResetEmailAsync(user, _o.BaseUrl + "/?reset=" + token, HttpContext.RequestAborted);
            return Ok(new { message = SameReply });
        }

        public record ResetDto(string? Token, string? NewPassword);

        [HttpPost("reset-password")]
        public async Task<IActionResult> Reset([FromBody] ResetDto dto)
        {
            if (!Allow("r-ip:" + Address(), 30))
                return StatusCode(429, new { message = "Too many attempts. Please wait a few minutes and try again." });

            var token = (dto.Token ?? string.Empty).Trim();
            var next = dto.NewPassword ?? string.Empty;

            if (next.Length < 10)
                return BadRequest(new { message = "Use at least 10 characters for your new password." });
            if (next.Length > 200)
                return BadRequest(new { message = "That password is too long." });
            if (FvPasswords.IsDemoPassword(next))
                return BadRequest(new { message = "Please choose a password other than the shared demo password." });
            if (next.Distinct().Count() < 4)
                return BadRequest(new { message = "Choose a less predictable password." });

            const string BadLink = "This reset link is not valid any more. Please ask for a new one.";
            if (token.Length < 20 || token.Length > 200) return BadRequest(new { message = BadLink });

            var hash = Hash(token);
            var row = await _db.PasswordResets.FirstOrDefaultAsync(r => r.TokenHash == hash);
            var now = DateTime.UtcNow;
            if (row == null || row.UsedAt != null || row.ExpiresAt < now) return BadRequest(new { message = BadLink });

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == row.UserId);
            if (user == null) return BadRequest(new { message = BadLink });

            user.PasswordHash = FvPasswords.Hash(next);
            row.UsedAt = now;
            var others = await _db.PasswordResets.Where(r => r.UserId == user.Id && r.UsedAt == null && r.Id != row.Id).ToListAsync();
            foreach (var o in others) o.UsedAt = now;
            await _db.SaveChangesAsync();

            FvLoginGuard.Succeeded((user.Email ?? string.Empty).Trim().ToLower());
            return Ok(new { message = "Your password has been changed. You can sign in now." });
        }
    }
}
