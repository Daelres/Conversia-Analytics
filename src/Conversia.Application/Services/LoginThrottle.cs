namespace Conversia.Application.Services;

/// <summary>
/// In-memory per-account login brake shared by <see cref="AdminLoginThrottle"/> and <see cref="TenantLoginThrottle"/> (each a singleton
/// with its own state, so a flood against one kind of account never locks out the other). Without a client address, after
/// <see cref="Threshold"/> failures on an account every further failure doubles the wait, from <see cref="BaseDelay"/> up to <see cref="MaxDelay"/>.
/// With the client's address the brake is two-level, so a stranger who knows an email cannot keep its owner out: <see cref="Threshold"/>
/// failures lock that account for that address only, and <see cref="AccountWideThreshold"/> failures from any addresses lock the whole
/// account (a guesser who changes address). Failures are forgotten after <see cref="Window"/> without one. Memory is bounded: at most
/// <see cref="MaxAccounts"/> keys are tracked; expired ones go first, then the unlocked one that failed longest ago, and a locked key is
/// never evicted (when every key is locked a new one is not tracked).
/// </summary>
public abstract class LoginThrottle
{
    public const int Threshold = 5;
    public const int AccountWideThreshold = 20;
    public const int MaxAccounts = 10_000;
    public const int MaxKeyLength = 256;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    protected LoginThrottle(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>The accounts tracked now (for tests and diagnostics; never the emails).</summary>
    public int TrackedAccounts
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public TimeSpan? RetryAfter(string email) => RetryAfter(email, null);

    /// <summary>The wait before <paramref name="email"/> may be tried again from <paramref name="clientAddress"/> (null: the account as a whole).</summary>
    public TimeSpan? RetryAfter(string email, string? clientAddress)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            TimeSpan? wait = null;
            foreach (var (key, _) in KeysOf(email, clientAddress))
            {
                if (!_entries.TryGetValue(key, out var entry))
                {
                    continue;
                }

                if (IsExpired(entry, now))
                {
                    _entries.Remove(key);
                    continue;
                }

                if (entry.LockedUntil > now && (wait is null || entry.LockedUntil - now > wait))
                {
                    wait = entry.LockedUntil - now;
                }
            }

            return wait;
        }
    }

    public void RecordFailure(string email) => RecordFailure(email, null);

    public void RecordFailure(string email, string? clientAddress)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            foreach (var (key, threshold) in KeysOf(email, clientAddress))
            {
                if (_entries.TryGetValue(key, out var entry) && IsExpired(entry, now))
                {
                    _entries.Remove(key);
                    entry = null;
                }

                if (entry is null)
                {
                    if (!MakeRoom(now))
                    {
                        continue; // every tracked key is locked: never evict one to track a new key
                    }

                    entry = new Entry();
                    _entries[key] = entry;
                }

                entry.Failures++;
                entry.LastFailureAt = now;
                if (entry.Failures >= threshold)
                {
                    entry.LockedUntil = now + DelayFor(entry.Failures, threshold);
                }
            }
        }
    }

    public void Reset(string email) => Reset(email, null);

    /// <summary>A successful sign-in clears the account's failures and those of the address it came from.</summary>
    public void Reset(string email, string? clientAddress)
    {
        lock (_gate)
        {
            foreach (var (key, _) in KeysOf(email, clientAddress))
            {
                _entries.Remove(key);
            }
        }
    }

    /// <summary>The wait after the <paramref name="failures"/>-th failure: the base delay doubled for each failure past the threshold, capped.</summary>
    public static TimeSpan DelayFor(int failures) => DelayFor(failures, Threshold);

    /// <summary>The wait after the <paramref name="failures"/>-th failure on a key locked at <paramref name="threshold"/>.</summary>
    public static TimeSpan DelayFor(int failures, int threshold)
    {
        var doublings = Math.Clamp(failures - threshold, 0, 30);
        var seconds = BaseDelay.TotalSeconds * Math.Pow(2, doublings);
        return seconds >= MaxDelay.TotalSeconds ? MaxDelay : TimeSpan.FromSeconds(seconds);
    }

    // Without an address: the account key alone, locked at Threshold (the administrator's sign-in). With one: the account and address
    // key at Threshold, and the account key at AccountWideThreshold.
    private static IEnumerable<(string Key, int Threshold)> KeysOf(string email, string? clientAddress)
    {
        var account = KeyOf(email);
        if (string.IsNullOrEmpty(clientAddress))
        {
            yield return (account, Threshold);
            yield break;
        }

        yield return (account + "\n" + clientAddress, Threshold);
        yield return (account, AccountWideThreshold);
    }

    private static string KeyOf(string email)
    {
        var key = (email ?? string.Empty).Trim().ToLowerInvariant();
        return key.Length <= MaxKeyLength ? key : key[..MaxKeyLength];
    }

    private static bool IsExpired(Entry entry, DateTime now) => entry.LockedUntil <= now && now - entry.LastFailureAt > Window;

    private bool MakeRoom(DateTime now)
    {
        if (_entries.Count < MaxAccounts)
        {
            return true;
        }

        foreach (var key in _entries.Where(e => IsExpired(e.Value, now)).Select(e => e.Key).ToList())
        {
            _entries.Remove(key);
        }

        if (_entries.Count < MaxAccounts)
        {
            return true;
        }

        // The unlocked key that failed longest ago; a locked key is never evicted, or a flood of new emails would free it early.
        var oldest = _entries.Where(e => e.Value.LockedUntil <= now).OrderBy(e => e.Value.LastFailureAt).Select(e => e.Key).FirstOrDefault();
        if (oldest is null)
        {
            return false;
        }

        _entries.Remove(oldest);
        return true;
    }

    private sealed class Entry
    {
        public int Failures { get; set; }

        public DateTime LastFailureAt { get; set; }

        public DateTime LockedUntil { get; set; }
    }
}
