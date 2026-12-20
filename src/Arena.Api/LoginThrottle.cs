using Microsoft.Extensions.Options;

namespace Arena.Api;

/// <summary>
/// Stops password guessing against one account: after too many wrong
/// passwords in a row, that account can't log in for a few minutes, whatever
/// address the guesses come from. (Guessing from one address is also slowed
/// by the per-address rate limit in Program.cs.)
///
/// The lock is short on purpose: a long one would let anyone lock a player
/// out of their own account just by typing wrong passwords.
///
/// Kept in memory: fine for one instance of the service, and a restart only
/// forgets locks that would end in minutes anyway.
/// </summary>
public sealed class LoginThrottle(IOptions<AuthOptions> options, TimeProvider time)
{
    private const int MaxTracked = 10_000;

    private readonly Dictionary<string, (int Failures, DateTimeOffset LockedUntil)> _accounts = new();
    private readonly int _maxFailures = options.Value.MaxFailedLogins;
    private readonly TimeSpan _lockout = TimeSpan.FromMinutes(options.Value.LockoutMinutes);

    /// <summary>How long until this account may try again, or null if it may now.</summary>
    public TimeSpan? LockedFor(string normalizedUsername)
    {
        lock (_accounts)
        {
            if (!_accounts.TryGetValue(normalizedUsername, out var entry))
                return null;

            var left = entry.LockedUntil - time.GetUtcNow();
            return left > TimeSpan.Zero ? left : null;
        }
    }

    public void RecordFailure(string normalizedUsername)
    {
        var now = time.GetUtcNow();
        lock (_accounts)
        {
            _accounts.TryGetValue(normalizedUsername, out var entry);

            // A lock that has run out starts a fresh count.
            if (entry.LockedUntil != default && entry.LockedUntil <= now)
                entry = default;

            entry.Failures++;
            if (entry.Failures >= _maxFailures)
                entry.LockedUntil = now + _lockout;

            if (_accounts.Count >= MaxTracked && !_accounts.ContainsKey(normalizedUsername))
                ForgetOldEntries(now);
            _accounts[normalizedUsername] = entry;
        }
    }

    public void RecordSuccess(string normalizedUsername)
    {
        lock (_accounts)
            _accounts.Remove(normalizedUsername);
    }

    /// <summary>Someone trying thousands of different names mustn't grow this forever.</summary>
    private void ForgetOldEntries(DateTimeOffset now)
    {
        foreach (var pair in _accounts.Where(p => p.Value.LockedUntil <= now).ToList())
            _accounts.Remove(pair.Key);

        if (_accounts.Count >= MaxTracked)
            _accounts.Clear();
    }
}
