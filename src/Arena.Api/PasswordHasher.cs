using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Arena.Api;

/// <summary>
/// Stores passwords as salted PBKDF2-SHA512 hashes.
///
/// - Salt: 16 random bytes per password, so two players with the same
///   password get different hashes and precomputed tables are useless.
/// - Iterations: the hash is repeated many times so each guess is slow for an
///   attacker who steals the database, while one log-in stays quick.
/// - The iteration count is stored with the hash, so it can be raised later:
///   old hashes still verify and are upgraded at the next log-in.
///
/// Stored as "pbkdf2-sha512$iterations$salt$hash" (salt and hash in base64).
/// </summary>
public sealed class PasswordHasher(int iterations)
{
    public const int RecommendedIterations = 210_000;

    private const string Prefix = "pbkdf2-sha512";
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public int Iterations { get; } = iterations > 0 ? iterations : throw new ArgumentOutOfRangeException(nameof(iterations));

    public string Hash(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] hash = Derive(password, salt, Iterations);
        return string.Join('$', Prefix, Iterations.ToString(CultureInfo.InvariantCulture),
            Convert.ToBase64String(salt), Convert.ToBase64String(hash));
    }

    /// <summary>
    /// Checks a password against a stored hash. <paramref name="needsRehash"/>
    /// is true when it matched but was hashed with fewer iterations than now.
    /// </summary>
    public bool Verify(string password, string stored, out bool needsRehash)
    {
        needsRehash = false;

        string[] parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Prefix ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int iterations) || iterations <= 0)
            return false;

        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        byte[] actual = Derive(password, salt, iterations);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            return false;

        needsRehash = iterations < Iterations;
        return true;
    }

    /// <summary>
    /// Does the same work as checking a real password, for log-ins with an
    /// unknown username, so timing doesn't reveal which names exist.
    /// </summary>
    public void VerifyNothing(string password) => Verify(password, _dummy, out _);

    // Made up front: making it during the first unknown-name log-in would
    // make that log-in slower, which is exactly the clue this avoids.
    private readonly string _dummy = MakeDummy(iterations);

    private static string MakeDummy(int iterations) =>
        $"{Prefix}${iterations.ToString(CultureInfo.InvariantCulture)}$" +
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(SaltBytes)) + "$" +
        Convert.ToBase64String(new byte[HashBytes]);

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA512, HashBytes);
}
