using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Flowverge.Api.Data;
using Flowverge.Api.Models;
using Flowverge.Api.Security;
using Flowverge.Api.Services;

namespace Flowverge.Api.Controllers
{
    // The "Due-date reminders" switch and the "send me my reminders now" button.
    // It shares the /api/v1/notify address with NotifyController but is its own file.
    [ApiController]
    [Route("api/v1/notify")]
    public class ReminderController : ControllerBase
    {
        private readonly FlowvergeDbContext _db;
        private readonly NotifyService _n;
        private readonly ReminderService _r;

        public ReminderController(FlowvergeDbContext db, NotifyService notify, ReminderService reminders)
        {
            _db = db;
            _n = notify;
            _r = reminders;
        }

        private FvUser Me => FvAuth.Current(HttpContext)!;

        [HttpGet("reminder-pref")]
        [FvAuthorize]
        public async Task<IActionResult> GetPref()
        {
            var id = Me.Id;
            var pref = await _db.NotificationPrefs.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == id);
            return Ok(new { reminders = pref == null || pref.Reminders });
        }

        public record ReminderPrefDto(bool? Reminders);

        [HttpPut("reminder-pref")]
        [FvAuthorize]
        public async Task<IActionResult> SavePref([FromBody] ReminderPrefDto dto)
        {
            var id = Me.Id;
            var pref = await _db.NotificationPrefs.FirstOrDefaultAsync(p => p.UserId == id);
            if (pref == null)
            {
                pref = new NotificationPref { UserId = id };
                _db.NotificationPrefs.Add(pref);
            }
            if (dto.Reminders.HasValue) pref.Reminders = dto.Reminders.Value;
            pref.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return Ok(new { reminders = pref.Reminders });
        }

        [HttpPost("test-reminders")]
        [FvAuthorize]
        public async Task<IActionResult> TestReminders()
        {
            var id = Me.Id;
            var ct = HttpContext.RequestAborted;
            var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);
            if (user == null) return Unauthorized(new { message = "Please sign in again." });

            var result = await _r.SendNowAsync(user, ct);
            if (result.Queued > 0) await _n.DeliverAsync(ct, user.Id, "reminder");
            return Ok(new { sent = result.Queued > 0, items = result.Items, message = result.Message });
        }
    }
}
