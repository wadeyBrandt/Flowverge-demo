using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Flowverge.Api.Security
{
    // ----------------------------------------------------------------------
    // Password storage
    //   New format : "pbkdf2$<iterations>$<salt base64>$<hash base64>"
    //                (PBKDF2-SHA256, a random salt per password)
    //   Old format : 64 hex characters (SHA-256 with one shared salt).
    //                Still accepted, and upgraded to the new format the next
    //                time that person signs in with the same password.
    //   Nobody's password changes: only the way it is stored.
    // ----------------------------------------------------------------------
    public static class FvPasswords
    {
        private const string Prefix = "pbkdf2";
        private const int Iterations = 120_000;
        private const int SaltBytes = 16;
        private const int HashBytes = 32;

        // The original seeded demo users were stored with placeholder hashes that only ever
        // matched the demo password. They keep working, and are upgraded on their next sign-in.
        private const string DemoPassword = "Flowverge123!";
        private static readonly string[] SeedPlaceholders =
        {
            "2c7b1e7b8d4a0f6c9a5e3b1d7f2c4a8e6b0d9f1a3c5e7b9d1f3a5c7e9b1d3f5a",
            "9f7d5a8b4e3c2a1f6d8e0b7c5a4f3e2d1c0b9a8f7e6d5c4b3a2f1e0d9c8b7a6f"
        };

        public static string Hash(string password)
        {
            var salt = RandomNumberGenerator.GetBytes(SaltBytes);
            var hash = Rfc2898DeriveBytes.Pbkdf2(password ?? string.Empty, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
            return $"{Prefix}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
        }

        public static bool IsModern(string? stored)
        {
            return !string.IsNullOrEmpty(stored) && stored.StartsWith(Prefix + "$", StringComparison.Ordinal);
        }

        // needsUpgrade = true when the password was right but stored in an older format
        public static bool Verify(string password, string? stored, out bool needsUpgrade)
        {
            needsUpgrade = false;
            password ??= string.Empty;
            stored ??= string.Empty;

            if (IsModern(stored))
            {
                var parts = stored.Split('$');
                if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations) || iterations < 1) return false;
                try
                {
                    var salt = Convert.FromBase64String(parts[2]);
                    var expected = Convert.FromBase64String(parts[3]);
                    if (expected.Length == 0) return false;
                    var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
                    var ok = CryptographicOperations.FixedTimeEquals(actual, expected);
                    needsUpgrade = ok && iterations < Iterations;
                    return ok;
                }
                catch (FormatException)
                {
                    return false;
                }
            }

            // Older SHA-256 format
            if (FixedEquals(LegacyHash(password), stored.Trim().ToLowerInvariant()))
            {
                needsUpgrade = true;
                return true;
            }

            // Original seeded demo accounts
            if (password == DemoPassword && Array.IndexOf(SeedPlaceholders, stored.Trim().ToLowerInvariant()) >= 0)
            {
                needsUpgrade = true;
                return true;
            }
            return false;
        }

        // Spend roughly the same time when the email is unknown, so response time does not reveal which emails exist
        public static void DummyVerify(string password)
        {
            Rfc2898DeriveBytes.Pbkdf2(password ?? string.Empty, new byte[SaltBytes], Iterations, HashAlgorithmName.SHA256, HashBytes);
        }

        public static string LegacyHash(string password)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"fv_salt_2026:{password}"));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        public static bool IsDemoPassword(string? password) => password == DemoPassword;

        private static bool FixedEquals(string a, string b)
        {
            var x = Encoding.UTF8.GetBytes(a);
            var y = Encoding.UTF8.GetBytes(b);
            return x.Length == y.Length && CryptographicOperations.FixedTimeEquals(x, y);
        }
    }

    // ----------------------------------------------------------------------
    // Sign-in throttling
    //   * 5 wrong passwords for one email within 15 minutes -> that email waits 15 minutes
    //   * 30 wrong passwords from one network address within 15 minutes -> that address waits 15 minutes
    //   Kept in memory: a restart or redeploy clears it, which is fine for one Render instance.
    // ----------------------------------------------------------------------
    public static class FvLoginGuard
    {
        public const int MaxPerAccount = 5;
        public const int MaxPerAddress = 30;
        public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
        public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);

        private sealed class Entry
        {
            public int Failures;
            public DateTime WindowStart;
            public DateTime? LockedUntil;
        }

        private static readonly ConcurrentDictionary<string, Entry> Entries = new ConcurrentDictionary<string, Entry>();

        private static string AccountKey(string email) => "a:" + (email ?? string.Empty).Trim().ToLowerInvariant();
        private static string AddressKey(string? ip) => "i:" + (string.IsNullOrWhiteSpace(ip) ? "unknown" : ip);

        // Returns how long the caller must wait, or null when sign-in may be attempted
        public static TimeSpan? Blocked(string email, string? ip)
        {
            var now = DateTime.UtcNow;
            TimeSpan? wait = null;
            foreach (var key in new[] { AccountKey(email), AddressKey(ip) })
            {
                if (!Entries.TryGetValue(key, out var e)) continue;
                lock (e)
                {
                    if (e.LockedUntil.HasValue && e.LockedUntil.Value > now)
                    {
                        var left = e.LockedUntil.Value - now;
                        if (!wait.HasValue || left > wait.Value) wait = left;
                    }
                }
            }
            return wait;
        }

        public static void Failed(string email, string? ip)
        {
            Record(AccountKey(email), MaxPerAccount);
            Record(AddressKey(ip), MaxPerAddress);
            Tidy();
        }

        // A correct password clears that account's count (the address count is left alone)
        public static void Succeeded(string email)
        {
            Entries.TryRemove(AccountKey(email), out _);
        }

        private static void Record(string key, int max)
        {
            var now = DateTime.UtcNow;
            var e = Entries.GetOrAdd(key, _ => new Entry { WindowStart = now });
            lock (e)
            {
                if (now - e.WindowStart > Window) { e.Failures = 0; e.WindowStart = now; e.LockedUntil = null; }
                e.Failures++;
                if (e.Failures >= max) e.LockedUntil = now.Add(LockFor);
            }
        }

        private static void Tidy()
        {
            if (Entries.Count < 5000) return;
            var now = DateTime.UtcNow;
            var cutoff = now - Window - LockFor;
            foreach (var pair in Entries)
            {
                if (pair.Value.WindowStart < cutoff && (!pair.Value.LockedUntil.HasValue || pair.Value.LockedUntil.Value < now))
                    Entries.TryRemove(pair.Key, out _);
            }
        }

        public static string WaitMessage(TimeSpan wait)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes));
            return $"Too many sign-in attempts. Please wait {minutes} minute{(minutes == 1 ? "" : "s")} and try again.";
        }
    }
}
