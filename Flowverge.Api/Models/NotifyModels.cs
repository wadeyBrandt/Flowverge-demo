using System;
using System.ComponentModel.DataAnnotations;

namespace Flowverge.Api.Models
{
    // A browser or phone that has agreed to receive push alerts for one person.
    public class PushDevice
    {
        [Key]
        public int Id { get; set; }
        public int UserId { get; set; }
        public string Endpoint { get; set; } = string.Empty;
        public string P256dh { get; set; } = string.Empty;
        public string Auth { get; set; } = string.Empty;
        public string UserAgent { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? LastUsedAt { get; set; }
    }

    // What one person wants to be told about. No row means "everything on".
    public class NotificationPref
    {
        [Key]
        public int Id { get; set; }
        public int UserId { get; set; }
        public bool EmailOn { get; set; } = true;
        public bool PushOn { get; set; } = true;
        public bool Waiting { get; set; } = true;     // work waiting on me (approvals, supplier work)
        public bool Decisions { get; set; } = true;   // approved / changes requested on my requests
        public bool Digest { get; set; } = true;      // the morning summary
        public bool Reminders { get; set; } = true;   // due-date reminders (due today, overdue, waiting too long, launch at risk)
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    // Every message Flowverge has decided to send. One row per person, per event, per channel.
    // The (UserId, DedupeKey, Channel) combination is unique, so the same event is never sent twice.
    public class NotificationOutbox
    {
        [Key]
        public int Id { get; set; }
        public int UserId { get; set; }
        public string Kind { get; set; } = string.Empty;       // wait | supplier | decision | withdrawn | digest | reminder | reset | test
        public string Channel { get; set; } = string.Empty;    // Email | Push | None (recorded, but nothing to send)
        public string DedupeKey { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public string Html { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Status { get; set; } = "Pending";        // Pending | Sent | Failed | Skipped
        public int Attempts { get; set; }
        public string Error { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? LastAttemptAt { get; set; }
        public DateTime? SentAt { get; set; }
    }

    // Small key / value store (the push keys, and the "already caught up" markers).
    public class NotifySetting
    {
        [Key]
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    // A single-use link for "Forgot password". Only a hash of the link's secret is stored.
    public class PasswordResetToken
    {
        [Key]
        public int Id { get; set; }
        public int UserId { get; set; }
        public string TokenHash { get; set; } = string.Empty;
        public DateTime ExpiresAt { get; set; }
        public DateTime? UsedAt { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    // Remembers every due-date reminder that has been handled for a person, so it is never sent twice.
    public class ReminderMark
    {
        [Key]
        public int Id { get; set; }
        public int UserId { get; set; }
        public string EventKey { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
