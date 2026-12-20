using System.Security.Cryptography;
using Arena.Api.Data;
using Arena.Shared.Auth;
using Microsoft.Extensions.Options;

namespace Arena.Api;

/// <summary>Issues and checks <see cref="AccessToken"/>s with this service's key and clock.</summary>
public sealed class TokenService
{
    private readonly byte[] _key;
    private readonly TimeSpan _lifetime;
    private readonly TimeProvider _time;

    public TokenService(IOptions<AuthOptions> options, IHostEnvironment environment, TimeProvider time, ILogger<TokenService> log)
    {
        _time = time;
        _lifetime = TimeSpan.FromMinutes(options.Value.TokenLifetimeMinutes);
        _key = LoadKey(options.Value.TokenKey, environment, log);
    }

    public (string Token, DateTimeOffset ExpiresAt) Issue(Account account)
    {
        // Whole seconds, because that's what the token stores.
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds((_time.GetUtcNow() + _lifetime).ToUnixTimeSeconds());
        var claims = new TokenClaims(account.Id, account.Username, expiresAt.ToUnixTimeSeconds());
        return (AccessToken.Create(claims, _key), expiresAt);
    }

    public bool TryRead(string token, out TokenClaims claims) =>
        AccessToken.TryVerify(token, _key, _time.GetUtcNow().ToUnixTimeSeconds(), out claims);

    private static byte[] LoadKey(string? configured, IHostEnvironment environment, ILogger log)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            if (!environment.IsDevelopment())
                throw new InvalidOperationException("Auth:TokenKey must be set (base64, at least 32 bytes) outside development.");

            log.LogWarning("Auth:TokenKey is not set; using a random key, so tokens stop working when the service restarts.");
            return RandomNumberGenerator.GetBytes(AccessToken.MinKeyBytes);
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(configured);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("Auth:TokenKey must be base64.");
        }

        if (key.Length < AccessToken.MinKeyBytes)
            throw new InvalidOperationException($"Auth:TokenKey must be at least {AccessToken.MinKeyBytes} bytes.");
        return key;
    }
}
