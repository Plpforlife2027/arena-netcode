using System.Text;
using Arena.Shared.Auth;

namespace Arena.Tests;

public class AccessTokenTests
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("a test key that is 32 bytes long");
    private static readonly byte[] OtherKey = Encoding.UTF8.GetBytes("another key, also 32 bytes long!");
    private const long Now = 1_800_000_000;

    private static string MakeToken(long expiresAt = Now + 3600) =>
        AccessToken.Create(new TokenClaims(42, "Benny_1", expiresAt), Key);

    [Fact]
    public void ValidToken_GivesBackWhoAndUntilWhen()
    {
        Assert.True(AccessToken.TryVerify(MakeToken(), Key, Now, out var claims));
        Assert.Equal(42, claims.AccountId);
        Assert.Equal("Benny_1", claims.Username);
        Assert.Equal(Now + 3600, claims.ExpiresAtUnixSeconds);
    }

    [Fact]
    public void ExpiredToken_IsRejected_FromTheSecondItExpires()
    {
        string token = MakeToken(expiresAt: Now + 10);
        Assert.True(AccessToken.TryVerify(token, Key, Now + 9, out _));
        Assert.False(AccessToken.TryVerify(token, Key, Now + 10, out _));
    }

    [Fact]
    public void TokenFromAnotherKey_IsRejected()
    {
        string forged = AccessToken.Create(new TokenClaims(42, "Benny_1", Now + 3600), OtherKey);
        Assert.False(AccessToken.TryVerify(forged, Key, Now, out _));
    }

    [Theory]
    [InlineData("1|1|Admin|1900000000")]     // Someone else's account
    [InlineData("1|42|Benny_1|9999999999")]  // A later expiry
    public void ChangingTheReadablePart_BreaksTheSignature(string payload)
    {
        string signature = MakeToken().Split('.')[1];
        string changed = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.False(AccessToken.TryVerify(changed + "." + signature, Key, Now, out _));
    }

    [Fact]
    public void ChangingAnySingleCharacter_IsRejected()
    {
        string token = MakeToken();
        for (int i = 0; i < token.Length; i++)
        {
            char replacement = token[i] == 'A' ? 'B' : 'A';
            string changed = token.Remove(i, 1).Insert(i, replacement.ToString());
            Assert.False(AccessToken.TryVerify(changed, Key, Now, out _), $"accepted with character {i} changed");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("abc")]
    [InlineData("abc.")]
    [InlineData(".abc")]
    [InlineData("a.b.c")]
    [InlineData("YWJj.YWJj")]
    [InlineData("YWJj=.YWJj")]
    [InlineData("Y.Y")]
    [InlineData("💥.💥")]
    public void Garbage_IsRejectedWithoutThrowing(string? token)
    {
        Assert.False(AccessToken.TryVerify(token, Key, Now, out _));
    }

    [Fact]
    public void HugeToken_IsRejected()
    {
        Assert.False(AccessToken.TryVerify(new string('A', 100_000) + ".A", Key, Now, out _));
    }

    [Fact]
    public void ShortKey_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => AccessToken.Create(new TokenClaims(1, "abc", Now), new byte[16]));
        Assert.Throws<ArgumentException>(() => AccessToken.TryVerify("a.b", new byte[16], Now, out _));
    }

    [Fact]
    public void TokenIsSmallAndSafeForHeaders()
    {
        string token = MakeToken();
        Assert.InRange(token.Length, 40, 120);
        Assert.Matches("^[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+$", token);
    }
}
