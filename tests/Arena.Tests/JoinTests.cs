using System.Text;
using Arena.Server;
using Arena.Shared.Auth;
using Arena.Shared.Protocol;

namespace Arena.Tests;

/// <summary>Who the game server lets in, and what name everyone sees.</summary>
public class JoinTests
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("game server test key, 32 bytes!!");
    private const long Now = 1_800_000_000;

    private readonly FakeTransport _net = new();

    private GameServer MakeServer(bool allowGuests = true, byte[]? key = null) =>
        new(new World(), _net, rules: new JoinRules { TokenKey = key ?? Key, AllowGuests = allowGuests, UnixNow = () => Now });

    private static string Token(int accountId, string username, long expiresAt = Now + 3600, byte[]? key = null) =>
        AccessToken.Create(new TokenClaims(accountId, username, expiresAt), key ?? Key);

    private static void Join(GameServer server, int connection, string token = "")
    {
        server.OnConnected(connection);
        server.OnReceive(connection, Packets.Encode(new JoinRequest(Packets.ProtocolVersion, token)));
    }

    private RejectReason? RejectionOf(int connection) =>
        _net.Disconnected.Where(d => d.Connection == connection).Select(d => d.Farewell).OfType<JoinRejected>()
            .Select(r => (RejectReason?)r.Reason).FirstOrDefault();

    [Fact]
    public void ValidToken_JoinsUnderTheUsername_AndEveryoneIsTold()
    {
        var server = MakeServer();
        Join(server, 1, Token(7, "Benny"));
        Join(server, 2, Token(8, "Ana"));

        int benny = _net.SentTo<Welcome>(1).Single().PlayerId;
        int ana = _net.SentTo<Welcome>(2).Single().PlayerId;

        // Each learns both names, by player id.
        foreach (int connection in new[] { 1, 2 })
        {
            var names = _net.SentTo<PlayerInfo>(connection).ToDictionary(i => i.PlayerId, i => i.Name);
            Assert.Equal("Benny", names[benny]);
            Assert.Equal("Ana", names[ana]);
        }

        Assert.All(_net.Sent.Where(s => s.Message is PlayerInfo), s => Assert.Equal(Delivery.Reliable, s.Delivery));
        Assert.DoesNotContain(_net.SentTo<PlayerInfo>(1), i => i.IsGuest);
    }

    [Fact]
    public void NoToken_JoinsAsAGuest_WithANameNoAccountCanHave()
    {
        var server = MakeServer();
        Join(server, 1);

        int id = _net.SentTo<Welcome>(1).Single().PlayerId;
        var info = _net.SentTo<PlayerInfo>(1).Single();
        Assert.True(info.IsGuest);
        Assert.Equal($"Guest {id}", info.Name);
        Assert.NotNull(AccountRules.UsernameProblem(info.Name)); // The space makes it impossible as a username.
    }

    [Fact]
    public void LoginRequired_TurnsGuestsAway()
    {
        var server = MakeServer(allowGuests: false);
        Join(server, 1);

        Assert.Equal(RejectReason.LoginRequired, RejectionOf(1));
        Assert.Empty(server.World.Players);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("other key")]
    [InlineData("damaged")]
    [InlineData("garbage")]
    public void BadToken_IsRejected_EvenWhenGuestsAreAllowed(string kind)
    {
        // Someone sending a bad token meant to log in, so silently making them
        // a guest would hide the problem.
        string token = kind switch
        {
            "expired" => Token(7, "Benny", expiresAt: Now),
            "other key" => Token(7, "Benny", key: new byte[32]),
            "damaged" => Token(7, "Benny")[..^3] + "abc",
            _ => "not a token at all",
        };

        var server = MakeServer();
        Join(server, 1, token);

        Assert.Equal(RejectReason.BadToken, RejectionOf(1));
        Assert.Empty(server.World.Players);
    }

    [Fact]
    public void SameAccountJoiningAgain_TakesOverFromTheOldConnection()
    {
        var server = MakeServer();
        Join(server, 1, Token(7, "Benny"));
        Join(server, 2, Token(9, "Ana"));
        int oldId = _net.SentTo<Welcome>(1).Single().PlayerId;

        Join(server, 3, Token(7, "Benny"));

        Assert.Equal(RejectReason.LoggedInElsewhere, RejectionOf(1));
        Assert.Null(RejectionOf(3));
        Assert.Equal(2, server.World.Players.Count);
        Assert.Contains(_net.SentTo<PlayerLeft>(2), left => left.PlayerId == oldId);
        Assert.Equal(2, server.ConnectionCount);
    }

    [Fact]
    public void TwoGuests_CanBothPlay()
    {
        var server = MakeServer();
        Join(server, 1);
        Join(server, 2);

        Assert.Equal(2, server.World.Players.Count);
        Assert.Empty(_net.Disconnected);
    }

    [Fact]
    public void WithoutAKey_TokensAreIgnored_AndEveryoneIsAGuest()
    {
        var server = new GameServer(new World(), _net);
        Join(server, 1, Token(7, "Benny"));

        Assert.True(_net.SentTo<PlayerInfo>(1).Single().IsGuest);
    }

    [Fact]
    public void OtherVersions_AreToldTheirVersionIsWrong_WhateverTheyLookLike()
    {
        // A version 3 JoinRequest: type byte and version only, no token.
        // (And a made-up version 9 with a layout we don't know.)
        var server = MakeServer();
        server.OnConnected(1);
        server.OnReceive(1, [(byte)MessageType.JoinRequest, 3, 0]);
        server.OnConnected(2);
        server.OnReceive(2, [(byte)MessageType.JoinRequest, 9, 0, 1, 2, 3, 0xFF]);

        Assert.Equal(RejectReason.WrongVersion, RejectionOf(1));
        Assert.Equal(RejectReason.WrongVersion, RejectionOf(2));
    }

    [Theory]
    [InlineData(new byte[] { 1, 4, 0, 5, (byte)'a', (byte)'b' })]             // Length says 5, only 2 follow
    [InlineData(new byte[] { 1, 4, 0, 2, (byte)'a', 0x07 })]                  // A control character
    [InlineData(new byte[] { 1, 4, 0, 2, 0xC3, 0xA9 })]                       // UTF-8, not ASCII
    [InlineData(new byte[] { 1, 4, 0, 1, (byte)'a', (byte)'b' })]             // Extra byte after the token
    [InlineData(new byte[] { 15, 1, 0, 0, 0, 0, 0 })]                         // PlayerInfo with an empty name
    [InlineData(new byte[] { 15, 1, 0, 0, 0, 2, 1, (byte)'a' })]              // PlayerInfo guest flag of 2
    public void BrokenTextFields_AreRejected(byte[] packet)
    {
        // Join requests must carry this version, or the rest is skipped unread.
        if (packet[0] == (byte)MessageType.JoinRequest)
            packet[1] = (byte)Packets.ProtocolVersion;

        Assert.False(Packets.TryDecode(packet, out _));
    }

    [Fact]
    public void TokenLongerThanAllowed_IsRejected()
    {
        var packet = new List<byte> { (byte)MessageType.JoinRequest, (byte)Packets.ProtocolVersion, 0, AccessToken.MaxLength + 1 };
        packet.AddRange(Enumerable.Repeat((byte)'A', AccessToken.MaxLength + 1));

        Assert.False(Packets.TryDecode(packet.ToArray(), out _));
    }
}
