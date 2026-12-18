using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Flowverge.Api.Data;
using Flowverge.Api.Models;

namespace Flowverge.Api.Security
{
    // Role keys exactly as stored in Users.Role
    public static class FvRoles
    {
        public const string SiteAdmin = "SiteAdmin";
        public const string Executive = "Executive";
        public const string BrandLead = "BrandLead";
        public const string MarketingOps = "MarketingOps";
        public const string Supplier = "Supplier";
    }

    // The signed-in person, always read fresh from the Users table (never trusted from the browser).
    public sealed class FvUser
    {
        public int Id { get; set; }
        public int WorkspaceId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string RoleLabel { get; set; } = string.Empty;
    }

    public static class FvAuth
    {
        public const string ItemKey = "fv.user";
        public const string MediaCookie = "fv_media";
        public const string MediaCookiePath = "/api/v1/proofing";
        public static readonly TimeSpan TokenLife = TimeSpan.FromHours(12);

        private static byte[] _key = RandomNumberGenerator.GetBytes(32);
        private static readonly Regex MediaPath =
            new Regex(@"^/api/v1/proofing/rounds/\d+/image/?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ------------------------------------------------------------------
        // Setup: call once from Program.cs. Returns a short note for the log.
        // ------------------------------------------------------------------
        public static string Initialise(string? secret, string? fallbackSeed)
        {
            if (!string.IsNullOrWhiteSpace(secret))
            {
                _key = SHA256.HashData(Encoding.UTF8.GetBytes("fv-token:" + secret));
                return "FLOWVERGE_TOKEN_SECRET";
            }
            if (!string.IsNullOrWhiteSpace(fallbackSeed))
            {
                _key = SHA256.HashData(Encoding.UTF8.GetBytes("fv-token-derived:" + fallbackSeed));
                return "derived from DATABASE_URL";
            }
            _key = RandomNumberGenerator.GetBytes(32);
            return "random key (everyone is signed out whenever the app restarts)";
        }

        // ------------------------------------------------------------------
        // Tokens: base64url(payload) + "." + base64url(HMAC-SHA256)
        // ------------------------------------------------------------------
        public static string IssueToken(AppUser user)
        {
            var exp = DateTimeOffset.UtcNow.Add(TokenLife).ToUnixTimeSeconds();
            var payload = "{\"v\":1,\"uid\":" + user.Id + ",\"ws\":" + user.WorkspaceId + ",\"exp\":" + exp + "}";
            var part = B64(Encoding.UTF8.GetBytes(payload));
            return part + "." + B64(Sign(part));
        }

        public static bool TryReadToken(string? token, out int userId)
        {
            userId = 0;
            if (string.IsNullOrWhiteSpace(token)) return false;
            var pieces = token.Split('.');
            if (pieces.Length != 2) return false;

            try
            {
                var expected = Sign(pieces[0]);
                var given = FromB64(pieces[1]);
                if (!CryptographicOperations.FixedTimeEquals(expected, given)) return false;

                using var doc = JsonDocument.Parse(FromB64(pieces[0]));
                var root = doc.RootElement;
                var exp = root.GetProperty("exp").GetInt64();
                if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return false;
                userId = root.GetProperty("uid").GetInt32();
                return userId > 0;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] Sign(string text)
        {
            using var hmac = new HMACSHA256(_key);
            return hmac.ComputeHash(Encoding.UTF8.GetBytes(text));
        }

        private static string B64(byte[] data)
        {
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static byte[] FromB64(string text)
        {
            var t = text.Replace('-', '+').Replace('_', '/');
            switch (t.Length % 4)
            {
                case 2: t += "=="; break;
                case 3: t += "="; break;
                case 1: throw new FormatException("Bad token.");
            }
            return Convert.FromBase64String(t);
        }

        // ------------------------------------------------------------------
        // Reading the caller
        // ------------------------------------------------------------------
        public static FvUser? Current(HttpContext http)
        {
            return http.Items.TryGetValue(ItemKey, out var value) ? value as FvUser : null;
        }

        public static bool IsHttps(HttpRequest request)
        {
            return request.IsHttps
                || string.Equals(request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase);
        }

        private static string? ReadToken(HttpRequest request)
        {
            var header = request.Headers["Authorization"].ToString();
            if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return header.Substring(7).Trim();

            // Images are loaded by <img> tags, which cannot send a header, so the proof image
            // endpoint (GET only) also accepts the HttpOnly cookie that sign-in sets.
            if (HttpMethods.IsGet(request.Method) && MediaPath.IsMatch(request.Path.Value ?? string.Empty))
            {
                if (request.Cookies.TryGetValue(MediaCookie, out var cookie)) return cookie;
            }
            return null;
        }

        public static async Task<FvUser?> ResolveAsync(HttpContext http)
        {
            var token = ReadToken(http.Request);
            if (!TryReadToken(token, out var userId)) return null;

            var db = http.RequestServices.GetRequiredService<FlowvergeDbContext>();
            var row = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
            if (row == null) return null;

            return new FvUser
            {
                Id = row.Id,
                WorkspaceId = row.WorkspaceId,
                FullName = row.FullName ?? string.Empty,
                Email = row.Email ?? string.Empty,
                Role = row.Role ?? string.Empty,
                RoleLabel = row.RoleLabel ?? string.Empty
            };
        }

        // ------------------------------------------------------------------
        // Access rules shared by every controller
        // ------------------------------------------------------------------
        public static bool CanAccessWorkspace(FvUser user, int workspaceId)
        {
            return user.Role == FvRoles.SiteAdmin || user.WorkspaceId == workspaceId;
        }

        public static bool CanSeeItem(FvUser user, WorkItem item)
        {
            if (!CanAccessWorkspace(user, item.WorkspaceId)) return false;
            if (user.Role == FvRoles.Supplier) return SupplierMatches(user, item.SupplierName);
            return true;
        }

        private static readonly HashSet<string> SupplierStopWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "studio", "team", "ltd", "pty", "the", "and", "display", "group", "agency", "partner",
            "partners", "design", "creative", "external", "supplier", "services",
            "gmail", "outlook", "hotmail", "yahoo", "icloud", "live"
        };

        // Same matching idea the page uses: a supplier account belongs to an item when its name or
        // email domain appears in the item's supplier name (CapePrint Studio -> "CapePrint & Display").
        public static bool SupplierMatches(FvUser user, string? supplierName)
        {
            var supplier = (supplierName ?? string.Empty).Trim().ToLowerInvariant();
            if (supplier.Length == 0 || supplier.Contains("internal")) return false;

            var domain = string.Empty;
            var at = user.Email.IndexOf('@');
            if (at >= 0)
            {
                var host = user.Email.Substring(at + 1);
                var dot = host.IndexOf('.');
                domain = dot > 0 ? host.Substring(0, dot) : host;
            }

            var raw = (ShortName(user.FullName) + " " + domain).ToLowerInvariant();
            return Regex.Split(raw, "[^a-z0-9]+")
                .Where(t => t.Length >= 4 && !SupplierStopWords.Contains(t))
                .Any(t => supplier.Contains(t));
        }

        // ------------------------------------------------------------------
        // Names (for audit trail and separation of duties)
        // ------------------------------------------------------------------
        // "Wade Brandt (Marketing Ops & Web Dev)" -> "Wade Brandt";  "Keron / Site Admin" -> "Keron"
        public static string ShortName(string? full)
        {
            var text = (full ?? string.Empty).Trim();
            var cut = text.IndexOfAny(new[] { '(', '/' });
            if (cut > 0) text = text.Substring(0, cut);
            text = text.Trim();
            return text.Length == 0 ? "User" : text;
        }

        // True when two names plausibly refer to the same person. "Keshia" matches "Keshia Basson",
        // because work items often store only a first name as owner.
        public static bool SameName(string? a, string? b)
        {
            var x = ShortName(a).ToLowerInvariant();
            var y = ShortName(b).ToLowerInvariant();
            if (x == "user" || y == "user") return false;
            if (x == y) return true;

            var xs = x.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var ys = y.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (xs.Length == 1 && ys.Length > 0 && xs[0] == ys[0]) return true;
            if (ys.Length == 1 && xs.Length > 0 && ys[0] == xs[0]) return true;
            return false;
        }

        // The audit label is the person's real role. A Site Admin who is using "View as" may keep the
        // "Site Admin (viewing as Brand Lead)" label the page sends, so the trail shows what happened.
        public static string ActorLabel(FvUser user, string? clientLabel)
        {
            var text = (clientLabel ?? string.Empty).Trim();
            var prefix = user.RoleLabel + " (viewing as ";
            if (user.Role == FvRoles.SiteAdmin
                && text.Length <= 80
                && text.StartsWith(prefix, StringComparison.Ordinal)
                && text.EndsWith(")", StringComparison.Ordinal))
            {
                return text;
            }
            return string.IsNullOrWhiteSpace(user.RoleLabel) ? user.Role : user.RoleLabel;
        }

        public static string Clip(string? value, int max)
        {
            var text = (value ?? string.Empty).Trim();
            return text.Length > max ? text.Substring(0, max) : text;
        }
    }

    // [FvAuthorize]                       -> any signed-in user
    // [FvAuthorize("BrandLead", "...")]   -> only those roles
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
    public sealed class FvAuthorizeAttribute : Attribute, IAsyncAuthorizationFilter
    {
        private readonly string[] _roles;

        public FvAuthorizeAttribute(params string[] roles)
        {
            _roles = roles ?? Array.Empty<string>();
        }

        public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
        {
            var http = context.HttpContext;
            var user = FvAuth.Current(http);

            if (user == null)
            {
                user = await FvAuth.ResolveAsync(http);
                if (user == null)
                {
                    context.Result = new JsonResult(new { message = "Please sign in again." }) { StatusCode = 401 };
                    return;
                }
                http.Items[FvAuth.ItemKey] = user;
            }

            if (_roles.Length > 0 && !_roles.Contains(user.Role))
            {
                context.Result = new JsonResult(new { message = "Your role does not have permission to do that." }) { StatusCode = 403 };
            }
        }
    }
}
