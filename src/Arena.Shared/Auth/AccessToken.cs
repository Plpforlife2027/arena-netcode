using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Arena.Shared.Auth
{
    /// <summary>Who a token says its holder is, and until when.</summary>
    public readonly struct TokenClaims
    {
        public TokenClaims(int accountId, string username, long expiresAtUnixSeconds)
        {
            AccountId = accountId;
            Username = username;
            ExpiresAtUnixSeconds = expiresAtUnixSeconds;
        }

        public int AccountId { get; }
        public string Username { get; }
        public long ExpiresAtUnixSeconds { get; }
    }

    /// <summary>
    /// A small signed token: "who you are, until when", plus an HMAC-SHA256
    /// signature over that made with a secret key only the servers know.
    ///
    /// Anyone can read a token, but changing a single character breaks the
    /// signature, and without the key nobody can make a new one. So any server
    /// holding the key can trust a token without asking the database. The game
    /// server uses this to know who is joining.
    ///
    /// Format: base64url(payload) "." base64url(signature), where payload is
    /// "1|accountId|username|expiresAtUnixSeconds" (1 is the format version).
    /// </summary>
    public static class AccessToken
    {
        /// <summary>HMAC-SHA256 keys should be at least as long as its output.</summary>
        public const int MinKeyBytes = 32;

        /// <summary>Real tokens are under 100 characters; anything far longer is rejected before any work. Fits in one length byte.</summary>
        public const int MaxLength = 200;

        private const string FormatVersion = "1";

        public static string Create(TokenClaims claims, byte[] key)
        {
            CheckKey(key);
            if (claims.AccountId <= 0)
                throw new ArgumentOutOfRangeException(nameof(claims), "Account id must be positive.");
            if (AccountRules.UsernameProblem(claims.Username) is string problem)
                throw new ArgumentException(problem, nameof(claims));

            string payload = string.Join("|",
                FormatVersion,
                claims.AccountId.ToString(CultureInfo.InvariantCulture),
                claims.Username,
                claims.ExpiresAtUnixSeconds.ToString(CultureInfo.InvariantCulture));

            byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);
            return ToBase64Url(payloadBytes) + "." + ToBase64Url(Sign(payloadBytes, key));
        }

        /// <summary>
        /// True only if the token was made with this key, is well formed, and
        /// hasn't expired at <paramref name="nowUnixSeconds"/>.
        /// </summary>
        public static bool TryVerify(string? token, byte[] key, long nowUnixSeconds, out TokenClaims claims)
        {
            CheckKey(key);
            claims = default;

            if (token == null || token.Length > MaxLength)
                return false;

            int dot = token.IndexOf('.');
            if (dot <= 0 || dot != token.LastIndexOf('.'))
                return false;

            if (!TryFromBase64Url(token.Substring(0, dot), out byte[] payloadBytes) ||
                !TryFromBase64Url(token.Substring(dot + 1), out byte[] signature))
                return false;

            // Check the signature before reading anything, and compare in
            // constant time so the time taken leaks nothing about the right one.
            if (!CryptographicOperations.FixedTimeEquals(Sign(payloadBytes, key), signature))
                return false;

            string[] parts = Encoding.UTF8.GetString(payloadBytes).Split('|');
            if (parts.Length != 4 || parts[0] != FormatVersion)
                return false;

            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int accountId) || accountId <= 0)
                return false;
            if (AccountRules.UsernameProblem(parts[2]) != null)
                return false;
            if (!long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out long expiresAt))
                return false;

            if (nowUnixSeconds >= expiresAt)
                return false;

            claims = new TokenClaims(accountId, parts[2], expiresAt);
            return true;
        }

        private static byte[] Sign(byte[] payload, byte[] key)
        {
            using var hmac = new HMACSHA256(key);
            return hmac.ComputeHash(payload);
        }

        private static void CheckKey(byte[] key)
        {
            if (key == null || key.Length < MinKeyBytes)
                throw new ArgumentException($"The signing key must be at least {MinKeyBytes} bytes.", nameof(key));
        }

        // Base64 made safe for URLs and headers: - and _ instead of + and /, no padding.
        private static string ToBase64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static bool TryFromBase64Url(string text, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (text.Length == 0 || text.IndexOfAny(new[] { '+', '/', '=' }) >= 0)
                return false;

            string padded = text.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 1: return false;
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
            }

            var buffer = new byte[padded.Length * 3 / 4];
            if (!Convert.TryFromBase64String(padded, buffer, out int written))
                return false;

            bytes = buffer.AsSpan(0, written).ToArray();

            // The last character can carry unused bits, so several spellings
            // decode to the same bytes. Accept only the one we would write,
            // so each token has exactly one valid form.
            return ToBase64Url(bytes) == text;
        }
    }
}
