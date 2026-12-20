using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Flowverge.Api.Data;
using Flowverge.Api.Security;

namespace Flowverge.Api.Controllers
{
    [ApiController]
    [Route("api/v1/auth")]
    public class AuthController : ControllerBase
    {
        private readonly FlowvergeDbContext _db;

        public AuthController(FlowvergeDbContext db)
        {
            _db = db;
        }

        // The quick-fill demo accounts are handy for demos but list every user. Set the environment
        // variable DEMO_ACCOUNTS=off on Render before real clients use the system.
        private static bool DemoAccountsEnabled()
        {
            var flag = Environment.GetEnvironmentVariable("DEMO_ACCOUNTS");
            return !string.Equals(flag, "off", StringComparison.OrdinalIgnoreCase);
        }

        private string? ClientAddress()
        {
            // Render sits behind a proxy: the first address in X-Forwarded-For is the visitor
            var forwarded = Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(forwarded)) return forwarded.Split(',')[0].Trim();
            return HttpContext.Connection.RemoteIpAddress?.ToString();
        }

        [HttpGet("demo-accounts")]
        public async Task<IActionResult> GetDemoAccounts()
        {
            if (!DemoAccountsEnabled()) return Ok(Array.Empty<object>());

            var users = await _db.Users
                .AsNoTracking()
                .OrderBy(u => u.Id)
                .Select(u => new
                {
                    u.Id,
                    u.Email,
                    u.FullName,
                    u.WorkspaceId,
                    u.Role,
                    u.RoleLabel
                })
                .ToListAsync();

            return Ok(users);
        }

        public record LoginRequestDto(string Email, string Password);

        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequestDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.Email) || string.IsNullOrWhiteSpace(dto.Password))
                return BadRequest(new { message = "Email and password are required." });
            if (dto.Email.Length > 200 || dto.Password.Length > 200)
                return BadRequest(new { message = "Email or password is too long." });

            var cleanEmail = dto.Email.Trim().ToLower();
            var ip = ClientAddress();

            var wait = FvLoginGuard.Blocked(cleanEmail, ip);
            if (wait.HasValue)
                return StatusCode(429, new { message = FvLoginGuard.WaitMessage(wait.Value) });

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email.ToLower() == cleanEmail);

            if (user == null)
            {
                FvPasswords.DummyVerify(dto.Password);
                FvLoginGuard.Failed(cleanEmail, ip);
                return Unauthorized(new { message = "Invalid email or password." });
            }

            if (!FvPasswords.Verify(dto.Password, user.PasswordHash, out var needsUpgrade))
            {
                FvLoginGuard.Failed(cleanEmail, ip);
                var after = FvLoginGuard.Blocked(cleanEmail, ip);
                return after.HasValue
                    ? StatusCode(429, new { message = FvLoginGuard.WaitMessage(after.Value) })
                    : Unauthorized(new { message = "Invalid email or password." });
            }

            FvLoginGuard.Succeeded(cleanEmail);

            // Same password, stronger storage. If saving fails, sign-in still succeeds and it is tried again next time.
            if (needsUpgrade)
            {
                try
                {
                    user.PasswordHash = FvPasswords.Hash(dto.Password);
                    await _db.SaveChangesAsync();
                }
                catch
                {
                    // ignore: the old hash still works
                }
            }

            // Signed token: it cannot be edited or invented by the browser.
            var token = FvAuth.IssueToken(user);

            // Proof images are loaded by <img> tags, which cannot send the token header.
            // This HttpOnly cookie is only ever read by the proof image endpoint.
            Response.Cookies.Append(FvAuth.MediaCookie, token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = FvAuth.IsHttps(Request),
                Path = FvAuth.MediaCookiePath,
                Expires = DateTimeOffset.UtcNow.Add(FvAuth.TokenLife),
                IsEssential = true
            });

            return Ok(new
            {
                token,
                user = new
                {
                    user.Id,
                    name = user.FullName,
                    email = user.Email,
                    workspaceId = user.WorkspaceId,
                    role = user.Role,
                    roleLabel = user.RoleLabel
                }
            });
        }

        // ------------------------------------------------------------------
        // Change my password (optional; nobody is ever forced to)
        // ------------------------------------------------------------------
        public record ChangePasswordDto(string? CurrentPassword, string? NewPassword);

        [HttpPost("change-password")]
        [FvAuthorize]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordDto dto)
        {
            var me = FvAuth.Current(HttpContext)!;
            var current = dto.CurrentPassword ?? string.Empty;
            var next = dto.NewPassword ?? string.Empty;
            var ip = ClientAddress();
            var key = (me.Email ?? string.Empty).Trim().ToLower();

            var wait = FvLoginGuard.Blocked(key, ip);
            if (wait.HasValue)
                return StatusCode(429, new { message = FvLoginGuard.WaitMessage(wait.Value) });

            if (current.Length == 0 || next.Length == 0)
                return BadRequest(new { message = "Enter your current password and a new one." });
            if (next.Length < 10)
                return BadRequest(new { message = "Use at least 10 characters for your new password." });
            if (next.Length > 200)
                return BadRequest(new { message = "That password is too long." });
            if (next == current)
                return BadRequest(new { message = "Your new password must be different from the current one." });
            if (FvPasswords.IsDemoPassword(next))
                return BadRequest(new { message = "Please choose a password other than the shared demo password." });
            if (next.Distinct().Count() < 4)
                return BadRequest(new { message = "Choose a less predictable password." });

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == me.Id);
            if (user == null) return Unauthorized(new { message = "Please sign in again." });

            if (!FvPasswords.Verify(current, user.PasswordHash, out _))
            {
                FvLoginGuard.Failed(key, ip);
                return BadRequest(new { message = "Your current password is not correct." });
            }

            user.PasswordHash = FvPasswords.Hash(next);
            await _db.SaveChangesAsync();
            FvLoginGuard.Succeeded(key);

            return Ok(new { message = "Your password has been changed." });
        }

        [HttpPost("logout")]
        public IActionResult Logout()
        {
            Response.Cookies.Delete(FvAuth.MediaCookie, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = FvAuth.IsHttps(Request),
                Path = FvAuth.MediaCookiePath
            });
            return Ok(new { message = "Signed out." });
        }

        // Used by the Site Admin screens when creating users. Now returns the stronger format.
        public static string HashPassword(string password)
        {
            return FvPasswords.Hash(password);
        }
    }
}
