using System.Numerics;
using System.Text;
using Arena.Server;
using Arena.Shared;
using Arena.Shared.Auth;
using Arena.Shared.Protocol;

namespace Arena.Tests;

/// <summary>Collects reported matches instead of sending them anywhere.</summary>
internal sealed class FakeReporter : IMatchReporter
{
    public List<MatchResult> Reports { get; } = [];
    public void Report(MatchResult result) => Reports.Add(result);
}

public class MatchTests
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("match tests signing key 32 bytes");
    private static readonly MatchRules Short = new() { MinPlayers = 2, MatchTicks = 100, ResultsTicks = 20, MinRatedTicks = 50 };

    private readonly FakeTransport _net = new();
    private readonly FakeReporter _reporter = new();
    private readonly GameServer _server;
    private uint _sequence;

    public MatchTests()
    {
        var rules = new JoinRules { TokenKey = Key, UnixNow = () => 1_800_000_000 };
        _server = new GameServer(new World(), _net, rules: rules, matchRules: Short, reporter: _reporter);
    }

    /// <summary>Joins with an account if a name is given, else as a guest. Returns the player id.</summary>
    private int Join(int connection, int? accountId = null, string? username = null)
    {
        string token = accountId is int id ? AccessToken.Create(new TokenClaims(id, username!, 1_900_000_000), Key) : "";
        _server.OnConnected(connection);
        _server.OnReceive(connection, Packets.Encode(new JoinRequest(Packets.ProtocolVersion, token)));
        return _net.SentTo<Welcome>(connection).Single().PlayerId;
    }

    /// <summary>Runs ticks with everyone standing still (so nobody stalls waiting for input).</summary>
    private void Run(int ticks, params int[] connections)
    {
        for (int t = 0; t < ticks; t++)
        {
            _sequence++;
            foreach (int c in connections)
                _server.OnReceive(c, Packets.Encode(new InputMessage(_sequence, InputFlags.None)));
            _server.Update(1);
        }
    }

    /// <summary>Has the player on <paramref name="shooter"/> fire right, once per call (cooldown respected).</summary>
    private void ShootRight(int shooter, params int[] others)
    {
        _sequence += Combat.FireCooldownTicks;
        _server.OnReceive(shooter, Packets.Encode(new InputMessage(_sequence, [PlayerInput.Firing(InputFlags.None, Vector2.UnitX, _server.World.Tick)])));
        foreach (int c in others)
            _server.OnReceive(c, Packets.Encode(new InputMessage(_sequence, InputFlags.None)));
        _server.Update(1);
    }

    private MatchState LastState(int connection) => _net.SentTo<MatchState>(connection).Last();

    [Fact]
    public void OnePlayer_Waits_AndNothingIsReported()
    {
        Join(1, 7, "Benny");
        Run(300, 1);

        Assert.Equal(MatchPhase.Waiting, _server.Match.Phase);
        Assert.Equal(new MatchState(MatchPhase.Waiting, 0), LastState(1));
        Assert.Empty(_reporter.Reports);
    }

    [Fact]
    public void SecondPlayer_StartsTheMatch_AndEveryoneIsToldWhenItEnds()
    {
        Join(1, 7, "Benny");
        Join(2, 8, "Ana");
        Run(1, 1, 2);

        Assert.Equal(MatchPhase.Playing, _server.Match.Phase);
        foreach (int c in new[] { 1, 2 })
            Assert.Equal(new MatchState(MatchPhase.Playing, (uint)(_server.World.Tick + Short.MatchTicks)), LastState(c));
        Assert.All(_net.Sent.Where(s => s.Message is MatchState), s => Assert.Equal(Delivery.Reliable, s.Delivery));
    }

    [Fact]
    public void FullMatch_EndsOnTime_WithEveryScore_AndIsReportedOnce()
    {
        int benny = Join(1, 7, "Benny");
        int ana = Join(2, 8, "Ana");
        Run(1, 1, 2);

        for (int i = 0; i < 4; i++)
            ShootRight(1, 2); // Four hits: Ana dies once.
        Run(Short.MatchTicks, 1, 2);

        var result = Assert.Single(_reporter.Reports);
        var byName = result.Players.ToDictionary(p => p.Name);
        Assert.Equal((7, 1, 0, false), (byName["Benny"].AccountId!.Value, byName["Benny"].Kills, byName["Benny"].Deaths, byName["Benny"].LeftEarly));
        Assert.Equal((8, 0, 1), (byName["Ana"].AccountId!.Value, byName["Ana"].Kills, byName["Ana"].Deaths));
        Assert.True(result.EndedAt >= result.StartedAt);
        Assert.NotEqual(Guid.Empty, result.Id);

        // Everyone sees the board, best first.
        foreach (int c in new[] { 1, 2 })
        {
            var board = Assert.Single(_net.SentTo<MatchResults>(c));
            Assert.Equal([benny, ana], board.Rows.Select(r => r.PlayerId));
            Assert.Equal("Benny", board.Rows[0].Name);
        }
    }

    [Fact]
    public void BetweenMatches_ShotsDoNothing_ThenANewMatchStartsFromZero()
    {
        Join(1, 7, "Benny");
        Join(2, 8, "Ana");
        Run(1, 1, 2);
        ShootRight(1, 2);
        Run(Short.MatchTicks, 1, 2);
        Assert.Equal(MatchPhase.Over, _server.Match.Phase);

        int shotsBefore = _net.SentTo<Shot>(1).Count();
        ShootRight(1, 2);
        Assert.Equal(shotsBefore, _net.SentTo<Shot>(1).Count());

        Run(Short.ResultsTicks, 1, 2);
        Assert.Equal(MatchPhase.Playing, _server.Match.Phase);
        Assert.All(_server.World.Players, p => Assert.Equal((Combat.MaxHealth, 0), (p.Health, p.Kills)));

        ShootRight(1, 2);
        Assert.Equal(shotsBefore + 1, _net.SentTo<Shot>(1).Count());
    }

    [Fact]
    public void LeavingEarly_StillCounts_WithTheScoreAtTheTime()
    {
        Join(1, 7, "Benny");
        Join(2, 8, "Ana");
        Join(3, 9, "Cyd");
        Run(1, 1, 2, 3);
        for (int i = 0; i < 4; i++)
            ShootRight(1, 2, 3); // Benny kills Ana (the nearest to the right).

        _server.OnDisconnected(2);
        Run(Short.MatchTicks, 1, 3);

        var ana = Assert.Single(_reporter.Reports).Players.Single(p => p.Name == "Ana");
        Assert.True(ana.LeftEarly);
        Assert.Equal(1, ana.Deaths);
    }

    [Fact]
    public void WhenEveryoneElseLeaves_TheMatchEndsAtOnce()
    {
        Join(1, 7, "Benny");
        Join(2, 8, "Ana");
        Run(Short.MinRatedTicks + 10, 1, 2);

        _server.OnDisconnected(2);
        Run(1, 1);

        Assert.Equal(MatchPhase.Over, _server.Match.Phase);
        Assert.Single(_reporter.Reports);
        Assert.True(Assert.Single(_net.SentTo<MatchResults>(1)).Rated);

        // Alone after the results: back to waiting, not a new match.
        Run(Short.ResultsTicks, 1);
        Assert.Equal(MatchPhase.Waiting, _server.Match.Phase);
    }

    [Fact]
    public void EndingEarly_TooSoon_IsShownButNotRated()
    {
        Join(1, 7, "Benny");
        Join(2, 8, "Ana");
        Run(10, 1, 2);

        _server.OnDisconnected(2); // A few seconds in: says nothing about skill.
        Run(1, 1);

        Assert.Equal(MatchPhase.Over, _server.Match.Phase);
        Assert.Empty(_reporter.Reports);
        Assert.False(Assert.Single(_net.SentTo<MatchResults>(1)).Rated);
    }

    [Fact]
    public void AMatchThatRunsItsFullTime_AlwaysCounts_HoweverShort()
    {
        var net = new FakeTransport();
        var reporter = new FakeReporter();
        var rules = new MatchRules { MatchTicks = 20, ResultsTicks = 20, MinRatedTicks = 50 };
        var server = new GameServer(new World(), net, matchRules: rules, reporter: reporter);
        foreach (int c in new[] { 1, 2 })
        {
            server.OnConnected(c);
            server.OnReceive(c, Packets.Encode(new JoinRequest(Packets.ProtocolVersion)));
        }

        for (uint t = 1; t <= 25; t++)
        {
            foreach (int c in new[] { 1, 2 })
                server.OnReceive(c, Packets.Encode(new InputMessage(t, InputFlags.None)));
            server.Update(1);
        }

        Assert.True(Assert.Single(reporter.Reports).Rated);
    }

    [Fact]
    public void JoiningMidMatch_TakesPart_AndLearnsTheTimeLeft()
    {
        Join(1, 7, "Benny");
        Join(2, 8, "Ana");
        Run(30, 1, 2);

        Join(3);
        Assert.Equal(_server.Match.State, LastState(3));

        Run(Short.MatchTicks, 1, 2, 3);
        var guest = Assert.Single(_reporter.Reports).Players.Single(p => p.AccountId is null);
        Assert.StartsWith("Guest ", guest.Name);
        Assert.True(guest.IsGuest);
    }

    [Fact]
    public void Ranking_IsMostKills_ThenFewestDeaths()
    {
        var result = new MatchResult(Guid.NewGuid(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
        [
            new PlayerResult(1, 1, "A", Kills: 2, Deaths: 5, LeftEarly: false),
            new PlayerResult(2, 2, "B", Kills: 3, Deaths: 9, LeftEarly: false),
            new PlayerResult(3, 3, "C", Kills: 2, Deaths: 1, LeftEarly: false),
        ]);

        Assert.Equal(["B", "C", "A"], result.Ranked.Select(p => p.Name));
    }

    [Fact]
    public void ResultsMessage_RoundTrips_AndRejectsBadRows()
    {
        var original = new MatchResults(
        [
            new ResultRow(3, "Benny", 12, 4, isGuest: false, leftEarly: false),
            new ResultRow(9, "Guest 9", 0, 7, isGuest: true, leftEarly: true),
        ]);
        byte[] bytes = Packets.Encode(original);

        Assert.True(Packets.TryDecode(bytes, out var decoded));
        Assert.Equal(original.Rows, ((MatchResults)decoded!).Rows);

        byte[] badFlags = (byte[])bytes.Clone();
        badFlags[1 + 1 + 1 + 4 + 2 + 2] = 4; // An unknown flag in the first row (after type, rated, count, id, kills, deaths).
        Assert.False(Packets.TryDecode(badFlags, out _));

        Assert.False(Packets.TryDecode([(byte)MessageType.MatchResults, 1, MatchResults.MaxRows + 1], out _));
        Assert.False(Packets.TryDecode([(byte)MessageType.MatchResults, 2, 0], out _)); // "Rated" is 0 or 1.

        Assert.True(Packets.TryDecode(Packets.Encode(new MatchResults([], rated: false)), out var unrated));
        Assert.False(((MatchResults)unrated!).Rated);
        Assert.False(Packets.TryDecode([(byte)MessageType.MatchState, 3, 0, 0, 0, 0], out _)); // Unknown phase.
    }
}
