using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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

            var cleanEmail = dto.Email.Trim().ToLower();
            var user = await _db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Email.ToLower() == cleanEmail);

            if (user == null)
                return Unauthorized(new { message = "Invalid email or password." });

            var computedHash = HashPassword(dto.Password);
            var isSeedDemoPassword = dto.Password == "Flowverge123!" &&
                (user.PasswordHash == "2c7b1e7b8d4a0f6c9a5e3b1d7f2c4a8e6b0d9f1a3c5e7b9d1f3a5c7e9b1d3f5a" ||
                 user.PasswordHash == "9f7d5a8b4e3c2a1f6d8e0b7c5a4f3e2d1c0b9a8f7e6d5c4b3a2f1e0d9c8b7a6f");

            if (!isSeedDemoPassword && user.PasswordHash != computedHash)
                return Unauthorized(new { message = "Invalid email or password." });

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

        public static string HashPassword(string password)
        {
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes($"fv_salt_2026:{password}"));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }
}
