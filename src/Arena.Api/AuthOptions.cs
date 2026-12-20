namespace Arena.Api;

/// <summary>Settings from the "Auth" section of appsettings.json or environment variables (Auth__TokenKey, or ARENA_TOKEN_KEY as the game server uses).</summary>
public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>
    /// Base64 secret for signing tokens, at least 32 bytes. Never commit a real
    /// one. If it's missing during development, a random key is made at start
    /// (so tokens stop working after a restart); in production it's required.
    /// </summary>
    public string? TokenKey { get; set; }

    public int TokenLifetimeMinutes { get; set; } = 60;

    /// <summary>
    /// PBKDF2 rounds per password check. 210,000 with SHA-512 is OWASP's
    /// recommendation; it makes each guess cost about 0.1 s of CPU.
    /// Tests lower it so they run fast.
    /// </summary>
    public int PasswordIterations { get; set; } = PasswordHasher.RecommendedIterations;

    /// <summary>Wrong passwords allowed for one account before it's locked for <see cref="LockoutMinutes"/>.</summary>
    public int MaxFailedLogins { get; set; } = 5;

    public int LockoutMinutes { get; set; } = 5;

    /// <summary>
    /// Secret that game servers send (header X-Server-Key) to report match
    /// results. Separate from the token key: it can only report matches, not
    /// sign tokens. Also read from ARENA_SERVER_KEY. If unset, reports are refused.
    /// </summary>
    public string? ServerKey { get; set; }

    /// <summary>Sign-up and log-in requests allowed per minute from one IP address.</summary>
    public int RequestsPerMinutePerAddress { get; set; } = 30;
}
