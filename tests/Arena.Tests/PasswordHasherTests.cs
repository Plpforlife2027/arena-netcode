using Arena.Api;
using Arena.Shared.Auth;

namespace Arena.Tests;

public class PasswordHasherTests
{
    private readonly PasswordHasher _hasher = new(iterations: 1000);

    [Fact]
    public void RightPassword_Matches_WrongOneDoesNot()
    {
        string stored = _hasher.Hash("correct horse");

        Assert.True(_hasher.Verify("correct horse", stored, out bool needsRehash));
        Assert.False(needsRehash);
        Assert.False(_hasher.Verify("correct hors", stored, out _));
        Assert.False(_hasher.Verify("Correct horse", stored, out _));
    }

    [Fact]
    public void SamePassword_GetsADifferentHashEachTime()
    {
        Assert.NotEqual(_hasher.Hash("same password"), _hasher.Hash("same password"));
    }

    [Fact]
    public void StoredForm_NamesTheMethodAndNeverHoldsThePassword()
    {
        string stored = _hasher.Hash("hunter2hunter2");

        Assert.StartsWith("pbkdf2-sha512$1000$", stored);
        Assert.DoesNotContain("hunter2", stored);
    }

    [Fact]
    public void OldHashWithFewerRounds_StillWorks_AndAsksToBeRedone()
    {
        string old = new PasswordHasher(500).Hash("password123");

        Assert.True(_hasher.Verify("password123", old, out bool needsRehash));
        Assert.True(needsRehash);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain text")]
    [InlineData("pbkdf2-sha512$x$AAAA$AAAA")]
    [InlineData("pbkdf2-sha512$0$AAAA$AAAA")]
    [InlineData("pbkdf2-sha512$1000$not base64!$AAAA")]
    [InlineData("md5$1000$AAAA$AAAA")]
    public void DamagedStoredHash_NeverMatches(string stored)
    {
        Assert.False(_hasher.Verify("anything", stored, out _));
    }

    [Theory]
    [InlineData("abc", true)]
    [InlineData("Benny_Lizardo_99", true)]
    [InlineData("ab", false)]
    [InlineData("Benny_Lizardo_999", false)]
    [InlineData("has space", false)]
    [InlineData("émile", false)]
    [InlineData("a-b-c", false)]
    [InlineData(null, false)]
    public void UsernameRules(string? username, bool allowed)
    {
        Assert.Equal(allowed, AccountRules.UsernameProblem(username) is null);
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, true)]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void PasswordLengthRules(int length, bool allowed)
    {
        Assert.Equal(allowed, AccountRules.PasswordProblem(new string('x', length)) is null);
    }
}
