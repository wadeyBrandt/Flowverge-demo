using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Flowverge.Api.Data;
using Flowverge.Api.Models;

namespace Flowverge.Api.Controllers
{
    [ApiController]
    [Route("api/v1/proofing")]
    public class ProofController : ControllerBase
    {
        private readonly FlowvergeDbContext _db;

        private const int MaxImageBytes = 3 * 1024 * 1024;
        private const int MaxDataUrlChars = 4_400_000;

        // Role keys sent by the browser (same trust model as the rest of the app for now).
        private static readonly string[] UploadRoles = { "MarketingOps", "BrandLead", "SiteAdmin", "Supplier" };
        private static readonly string[] DecideRoles = { "BrandLead", "Executive", "SiteAdmin" };
        private static readonly string[] CommentRoles = { "MarketingOps", "BrandLead", "SiteAdmin", "Supplier", "Executive" };

        public ProofController(FlowvergeDbContext db)
        {
            _db = db;
        }

        // ---------- helpers ----------

        private static string Clean(string? value, int max)
        {
            var text = (value ?? string.Empty).Trim();
            return text.Length > max ? text.Substring(0, max) : text;
        }

        // "Keron / Site Admin" -> "keron", "Wade Brandt (Marketing Ops)" -> "wade brandt"
        private static string NormName(string? value)
        {
            var text = (value ?? string.Empty).Trim();
            var cut = text.IndexOfAny(new[] { '(', '/' });
            if (cut > 0) text = text.Substring(0, cut);
            return text.Trim().ToLowerInvariant();
        }

        private static bool IsHttpUrl(string value)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        private static bool IsOpenForComments(ProofRound round)
        {
            return round.Status == "InReview" || round.Status == "ChangesRequested";
        }

        // ---------- reads ----------

        // One row per deliverable that has proofs: latest version, its status and open comment count.
        [HttpGet("summary")]
        public async Task<IActionResult> GetSummary([FromQuery] int workspaceId = 1)
        {
            var rounds = await _db.ProofRounds
                .AsNoTracking()
                .Where(r => r.WorkspaceId == workspaceId)
                .ToListAsync();

            var openComments = await _db.ProofComments
                .AsNoTracking()
                .Where(c => c.WorkspaceId == workspaceId && c.ParentCommentId == null && !c.IsResolved)
                .ToListAsync();

            var result = rounds
                .GroupBy(r => r.WorkItemId)
                .Select(g =>
                {
                    var latest = g.OrderByDescending(r => r.VersionNumber).First();
                    return new
                    {
                        workItemId = g.Key,
                        latestRoundId = latest.Id,
                        latestVersion = latest.VersionNumber,
                        status = latest.Status,
                        rounds = g.Count(),
                        openComments = openComments.Count(c => c.ProofRoundId == latest.Id)
                    };
                })
                .ToList();

            return Ok(result);
        }

        [HttpGet("items/{itemId:int}")]
        public async Task<IActionResult> GetItemProofing(int itemId)
        {
            var item = await _db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == itemId);
            if (item == null) return NotFound(new { message = "Deliverable not found." });

            var rounds = await _db.ProofRounds
                .AsNoTracking()
                .Where(r => r.WorkItemId == itemId)
                .OrderBy(r => r.VersionNumber)
                .ToListAsync();

            var comments = await _db.ProofComments
                .AsNoTracking()
                .Where(c => c.WorkItemId == itemId)
                .OrderBy(c => c.CreatedAt)
                .ThenBy(c => c.Id)
                .ToListAsync();

            return Ok(new
            {
                item = new { item.Id, item.ReferenceCode, item.Title, item.OwnerName, item.Stage },
                rounds,
                comments
            });
        }

        [HttpGet("rounds/{roundId:int}/image")]
        public async Task<IActionResult> GetImage(int roundId)
        {
            var image = await _db.ProofImages
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.ProofRoundId == roundId);
            if (image == null) return NotFound();

            Response.Headers["Cache-Control"] = "private, max-age=86400";
            return File(image.Bytes, string.IsNullOrWhiteSpace(image.ContentType) ? "image/jpeg" : image.ContentType);
        }

        // ---------- upload a new version ----------

        public record CreateRoundDto(
            string? Notes,
            string? LinkUrl,
            string? ImageDataUrl,
            string? ActorName,
            string? ActorRole,
            string? ActorRoleKey);

        [HttpPost("items/{itemId:int}/rounds")]
        public async Task<IActionResult> CreateRound(int itemId, [FromBody] CreateRoundDto dto)
        {
            if (!UploadRoles.Contains(dto.ActorRoleKey ?? string.Empty))
                return StatusCode(403, new { message = "Your role cannot upload proofs." });

            var item = await _db.WorkItems.FindAsync(itemId);
            if (item == null) return NotFound(new { message = "Deliverable not found." });

            var link = Clean(dto.LinkUrl, 500);
            if (link.Length > 0 && !IsHttpUrl(link))
                return BadRequest(new { message = "The proof link must start with http:// or https://." });

            byte[]? bytes = null;
            string? contentType = null;
            var dataUrl = dto.ImageDataUrl;
            if (!string.IsNullOrWhiteSpace(dataUrl))
            {
                if (dataUrl.Length > MaxDataUrlChars)
                    return BadRequest(new { message = "The image is too large. Please use one under 3 MB." });

                var comma = dataUrl.IndexOf(',');
                if (comma < 0 || comma > 80 || !dataUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                    return BadRequest(new { message = "The image could not be read." });

                var header = dataUrl.Substring(0, comma).ToLowerInvariant();
                if (!header.EndsWith(";base64", StringComparison.Ordinal))
                    return BadRequest(new { message = "The image could not be read." });

                contentType = header.Substring(5, header.Length - 12); // text between "data:" and ";base64"
                if (contentType != "image/png" && contentType != "image/jpeg" && contentType != "image/webp")
                    return BadRequest(new { message = "Only PNG, JPG or WebP images are supported. For a PDF, paste a link instead." });

                try
                {
                    bytes = Convert.FromBase64String(dataUrl.Substring(comma + 1));
                }
                catch (FormatException)
                {
                    return BadRequest(new { message = "The image could not be read." });
                }

                if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
                    return BadRequest(new { message = "The image must be under 3 MB." });
            }

            if (bytes == null && link.Length == 0)
                return BadRequest(new { message = "Add an image or a link to the proof." });

            var actorName = Clean(dto.ActorName, 80);
            if (actorName.Length == 0) actorName = "Workspace User";
            var actorRole = Clean(dto.ActorRole, 80);
            if (actorRole.Length == 0) actorRole = dto.ActorRoleKey ?? "Team Member";

            var lastVersion = await _db.ProofRounds
                .Where(r => r.WorkItemId == itemId)
                .MaxAsync(r => (int?)r.VersionNumber) ?? 0;

            var round = new ProofRound
            {
                WorkspaceId = item.WorkspaceId,
                WorkItemId = itemId,
                VersionNumber = lastVersion + 1,
                Notes = Clean(dto.Notes, 1000),
                LinkUrl = link.Length > 0 ? link : null,
                HasImage = bytes != null,
                Status = "InReview",
                UploadedBy = actorName,
                UploadedByRole = actorRole,
                CreatedAt = DateTime.UtcNow
            };
            _db.ProofRounds.Add(round);
            await _db.SaveChangesAsync();

            if (bytes != null)
            {
                try
                {
                    _db.ProofImages.Add(new ProofImage
                    {
                        ProofRoundId = round.Id,
                        ContentType = contentType ?? "image/jpeg",
                        Bytes = bytes
                    });
                    await _db.SaveChangesAsync();
                }
                catch
                {
                    // Do not leave an empty version behind if the artwork could not be stored.
                    _db.ChangeTracker.Clear();
                    var orphan = await _db.ProofRounds.FindAsync(round.Id);
                    if (orphan != null)
                    {
                        _db.ProofRounds.Remove(orphan);
                        await _db.SaveChangesAsync();
                    }
                    return StatusCode(500, new { message = "The image could not be saved. Please try again." });
                }
            }

            // Earlier versions that were still open are now superseded by this one.
            var older = await _db.ProofRounds
                .Where(r => r.WorkItemId == itemId && r.Id != round.Id
                            && (r.Status == "InReview" || r.Status == "ChangesRequested"))
                .ToListAsync();
            foreach (var previous in older) previous.Status = "Superseded";

            _db.ActivityLogs.Add(new ActivityLog
            {
                WorkspaceId = item.WorkspaceId,
                ReferenceCode = item.ReferenceCode,
                ActionType = "ProofUpdate",
                Description = $"Uploaded proof v{round.VersionNumber} for '{item.Title}'",
                ActorName = actorName,
                ActorRole = actorRole,
                Timestamp = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();

            return Ok(round);
        }

        // ---------- comments ----------

        public record CreateCommentDto(
            string? Body,
            double? PinX,
            double? PinY,
            int? ParentCommentId,
            string? ActorName,
            string? ActorRole,
            string? ActorRoleKey);

        [HttpPost("rounds/{roundId:int}/comments")]
        public async Task<IActionResult> CreateComment(int roundId, [FromBody] CreateCommentDto dto)
        {
            if (!CommentRoles.Contains(dto.ActorRoleKey ?? string.Empty))
                return StatusCode(403, new { message = "Your role cannot comment on proofs." });

            var round = await _db.ProofRounds.FindAsync(roundId);
            if (round == null) return NotFound(new { message = "Version not found." });
            if (!IsOpenForComments(round))
                return Conflict(new { message = "This version is locked, so comments are closed." });

            var body = Clean(dto.Body, 2000);
            if (body.Length == 0)
                return BadRequest(new { message = "Write a comment first." });

            double? pinX = null;
            double? pinY = null;
            int? pinNumber = null;
            int? parentId = null;

            if (dto.ParentCommentId.HasValue)
            {
                var parent = await _db.ProofComments.FindAsync(dto.ParentCommentId.Value);
                if (parent == null || parent.ProofRoundId != roundId || parent.ParentCommentId != null)
                    return BadRequest(new { message = "You can only reply to a comment on this version." });
                parentId = parent.Id;
            }
            else if (dto.PinX.HasValue || dto.PinY.HasValue)
            {
                if (!dto.PinX.HasValue || !dto.PinY.HasValue || !round.HasImage)
                    return BadRequest(new { message = "Pins need an image proof and a position on it." });

                var px = dto.PinX.Value;
                var py = dto.PinY.Value;
                if (double.IsNaN(px) || double.IsNaN(py) || px < 0 || px > 100 || py < 0 || py > 100)
                    return BadRequest(new { message = "The pin position is outside the image." });

                pinX = Math.Round(px, 2);
                pinY = Math.Round(py, 2);
                var maxPin = await _db.ProofComments
                    .Where(c => c.ProofRoundId == roundId)
                    .MaxAsync(c => (int?)c.PinNumber);
                pinNumber = (maxPin ?? 0) + 1;
            }

            var actorName = Clean(dto.ActorName, 80);
            if (actorName.Length == 0) actorName = "Workspace User";
            var actorRole = Clean(dto.ActorRole, 80);
            if (actorRole.Length == 0) actorRole = dto.ActorRoleKey ?? "Team Member";

            var comment = new ProofComment
            {
                WorkspaceId = round.WorkspaceId,
                WorkItemId = round.WorkItemId,
                ProofRoundId = roundId,
                ParentCommentId = parentId,
                Body = body,
                AuthorName = actorName,
                AuthorRole = actorRole,
                PinX = pinX,
                PinY = pinY,
                PinNumber = pinNumber,
                IsResolved = false,
                CreatedAt = DateTime.UtcNow
            };
            _db.ProofComments.Add(comment);
            await _db.SaveChangesAsync();

            return Ok(comment);
        }

        public record ResolveDto(bool Resolved, string? ActorName, string? ActorRole, string? ActorRoleKey);

        [HttpPost("comments/{commentId:int}/resolve")]
        public async Task<IActionResult> ResolveComment(int commentId, [FromBody] ResolveDto dto)
        {
            if (!CommentRoles.Contains(dto.ActorRoleKey ?? string.Empty))
                return StatusCode(403, new { message = "Your role cannot resolve comments." });

            var comment = await _db.ProofComments.FindAsync(commentId);
            if (comment == null) return NotFound(new { message = "Comment not found." });
            if (comment.ParentCommentId != null)
                return BadRequest(new { message = "Resolve the main comment, not a reply." });

            var round = await _db.ProofRounds.FindAsync(comment.ProofRoundId);
            if (round == null || !IsOpenForComments(round))
                return Conflict(new { message = "This version is locked, so comments can no longer change." });

            var actorName = Clean(dto.ActorName, 80);
            if (actorName.Length == 0) actorName = "Workspace User";

            comment.IsResolved = dto.Resolved;
            comment.ResolvedBy = dto.Resolved ? actorName : null;
            comment.ResolvedAt = dto.Resolved ? DateTime.UtcNow : (DateTime?)null;
            await _db.SaveChangesAsync();

            return Ok(comment);
        }

        // ---------- approve / request changes ----------

        public record DecisionDto(bool Approved, string? Notes, string? ActorName, string? ActorRole, string? ActorRoleKey);

        [HttpPost("rounds/{roundId:int}/decision")]
        public async Task<IActionResult> DecideRound(int roundId, [FromBody] DecisionDto dto)
        {
            var roleKey = dto.ActorRoleKey ?? string.Empty;
            if (!DecideRoles.Contains(roleKey))
                return StatusCode(403, new { message = "Only a Brand Lead, CMO or Site Admin can approve a proof." });

            var round = await _db.ProofRounds.FindAsync(roundId);
            if (round == null) return NotFound(new { message = "Version not found." });

            var item = await _db.WorkItems.FindAsync(round.WorkItemId);
            if (item == null) return NotFound(new { message = "Deliverable not found." });

            var latestVersion = await _db.ProofRounds
                .Where(r => r.WorkItemId == round.WorkItemId)
                .MaxAsync(r => r.VersionNumber);
            if (round.VersionNumber != latestVersion)
                return Conflict(new { message = "Only the newest version can be reviewed." });
            if (round.Status != "InReview")
                return Conflict(new { message = "This version has already been decided. Upload a new version to continue." });

            var actorName = Clean(dto.ActorName, 80);
            if (actorName.Length == 0) actorName = "Workspace User";
            var actorRole = Clean(dto.ActorRole, 80);
            if (actorRole.Length == 0) actorRole = roleKey;

            // Separation of duties (Site Admin is exempt, as elsewhere in the app)
            if (roleKey != "SiteAdmin")
            {
                var me = NormName(actorName);
                if (me.Length > 0 && me == NormName(item.OwnerName))
                    return BadRequest(new { message = "Self-approval blocked: you own this deliverable, so a peer or CMO must review it." });
                if (me.Length > 0 && me == NormName(round.UploadedBy))
                    return BadRequest(new { message = "You uploaded this version, so someone else must review it." });
            }

            var openCount = await _db.ProofComments.CountAsync(c =>
                c.ProofRoundId == roundId && c.ParentCommentId == null && !c.IsResolved);
            var note = Clean(dto.Notes, 500);

            if (dto.Approved && openCount > 0)
                return BadRequest(new
                {
                    message = openCount == 1
                        ? "Resolve the 1 open comment before approving."
                        : $"Resolve the {openCount} open comments before approving."
                });

            if (!dto.Approved && openCount == 0 && note.Length == 0)
                return BadRequest(new { message = "Add a comment or a note that explains what needs to change." });

            var plural = openCount == 1 ? string.Empty : "s";

            round.Status = dto.Approved ? "Approved" : "ChangesRequested";
            round.DecidedBy = actorName;
            round.DecidedAt = DateTime.UtcNow;
            round.DecisionNote = note.Length > 0 ? note : null;

            _db.ActivityLogs.Add(new ActivityLog
            {
                WorkspaceId = item.WorkspaceId,
                ReferenceCode = item.ReferenceCode,
                ActionType = "ProofUpdate",
                Description = dto.Approved
                    ? $"Approved proof v{round.VersionNumber} for '{item.Title}'"
                    : $"Requested changes on proof v{round.VersionNumber} for '{item.Title}' ({openCount} open comment{plural})",
                ActorName = actorName,
                ActorRole = actorRole,
                Timestamp = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();

            return Ok(round);
        }
    }
}
