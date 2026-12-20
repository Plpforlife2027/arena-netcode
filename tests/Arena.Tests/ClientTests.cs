using System.Diagnostics;
using Arena.Client;
using Arena.Server;
using Arena.Shared;
using Arena.Shared.Protocol;

namespace Arena.Tests;

/// <summary>
/// Tests the client library the Unity game uses, against the real server over UDP on this PC.
/// </summary>
[Collection(RealNetworkCollection.Name)]
public sealed class ClientTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly LiteNetTransport _transport = new();
    private readonly GameServer _server;
    private readonly List<ArenaClient> _clients = [];
    private readonly Dictionary<ArenaClient, InputFlags> _held = [];

    // Tick the server at its real rate, like Program.cs does, so timing matches the real game.
    private readonly FixedTicker _ticker = new(GameConstants.TickDelta);

    public ClientTests()
    {
        _server = new GameServer(new World(), _transport);
        _transport.Attach(_server);
        _transport.Start(0);
    }

    private ArenaClient Connect()
    {
        var client = new ArenaClient();
        _clients.Add(client);
        _held[client] = InputFlags.None;
        client.Connect("127.0.0.1", _transport.Port);
        return client;
    }

    private ArenaClient ConnectAndJoin()
    {
        var client = Connect();
        RunUntil(() => client.Status == ClientStatus.Joined, "joined");
        return client;
    }

    /// <summary>Runs the server and every client like frames of a game, until the condition holds.</summary>
    private void RunUntil(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        var last = clock.Elapsed;
        while (clock.Elapsed < Timeout)
        {
            var now = clock.Elapsed;
            float dt = (float)(now - last).TotalSeconds;
            last = now;

            _transport.Poll();
            _server.Update(_ticker.Advance(dt));
            foreach (var client in _clients)
                client.Update(dt, _held[client]);

            if (condition())
                return;

            Thread.Sleep(5);
        }

        Assert.Fail($"Timed out waiting for: {what}");
    }

    [Fact]
    public void Joining_GivesAPlayerIdAndOurPosition()
    {
        var client = ConnectAndJoin();

        Assert.NotNull(client.LocalPlayerId);
        RunUntil(() => client.Players.ContainsKey(client.LocalPlayerId!.Value), "own position arrives");
    }

    [Fact]
    public void HoldingRight_MovesUsRight_UsingTheServersPosition()
    {
        var client = ConnectAndJoin();
        int me = client.LocalPlayerId!.Value;
        RunUntil(() => client.Players.ContainsKey(me), "own position arrives");
        float startX = client.Players[me].X;

        _held[client] = InputFlags.Right;
        RunUntil(() => client.Players[me].X > startX + 1f, "moved right by 1 unit");
    }

    [Fact]
    public void ReleasingKeys_StopsMovement()
    {
        var client = ConnectAndJoin();
        int me = client.LocalPlayerId!.Value;
        RunUntil(() => client.Players.ContainsKey(me), "own position arrives");

        _held[client] = InputFlags.Up;
        RunUntil(() => client.Players[me].Y > 0.5f, "moved up");

        _held[client] = InputFlags.None;
        uint tick = client.LatestTick;
        RunUntil(() => client.LatestTick > tick + 10, "let the release reach the server");

        float stoppedAt = client.Players[me].Y;
        tick = client.LatestTick;
        RunUntil(() => client.LatestTick > tick + 10, "ten more updates");
        Assert.Equal(stoppedAt, client.Players[me].Y);
    }

    [Fact]
    public void InputIsSentAtTheTickRate_NotEveryFrame()
    {
        var client = ConnectAndJoin();
        var player = _server.World.Players.Single();
        _held[client] = InputFlags.Right;

        var clock = Stopwatch.StartNew();
        RunUntil(() => clock.Elapsed > TimeSpan.FromSeconds(1), "one second");

        // The loop runs ~200 frames a second; inputs should be about 30.
        Assert.InRange(player.LastInputSequence, 20u, 40u);
    }

    [Fact]
    public void TwoClients_SeeEachOther_AndLeavingRemovesThePlayer()
    {
        var a = ConnectAndJoin();
        var b = ConnectAndJoin();
        int idA = a.LocalPlayerId!.Value;

        var removed = new List<int>();
        b.PlayerRemoved += removed.Add;
        RunUntil(() => b.Players.ContainsKey(idA) && a.Players.Count == 2, "both see two players");

        a.Disconnect();

        RunUntil(() => !b.Players.ContainsKey(idA), "B removes A");
        Assert.Contains(idA, removed);
    }

    [Fact]
    public void OtherPlayer_MovesSmoothly_OnOurScreen()
    {
        var mover = ConnectAndJoin();
        var watcher = ConnectAndJoin();
        int moverId = mover.LocalPlayerId!.Value;
        RunUntil(() => watcher.SmoothedPlayers.ContainsKey(moverId), "watcher draws the mover");

        _held[mover] = InputFlags.Right;
        float startX = watcher.SmoothedPlayers[moverId].X;
        RunUntil(() => watcher.SmoothedPlayers[moverId].X > startX + 0.5f, "mover starts moving");

        // Record what the watcher would draw each frame for a while.
        var clock = Stopwatch.StartNew();
        var last = clock.Elapsed;
        float lastX = watcher.SmoothedPlayers[moverId].X;
        int frames = 0, stillFrames = 0;
        float worstOverspeed = 0f;
        RunUntil(() =>
        {
            var now = clock.Elapsed;
            float dt = (float)(now - last).TotalSeconds;
            last = now;

            float x = watcher.SmoothedPlayers[moverId].X;
            float step = x - lastX;
            lastX = x;
            frames++;

            if (step == 0f) stillFrames++;
            // Smoothed movement should never be much faster than real speed. The
            // limit is 2x: when one of the mover's inputs reaches the server
            // late, the server catches up by applying two inputs in one tick
            // (World.Step), so for a tick the mover really does go twice as far.
            // Plus 10% for the playback clock catching up, and timing slack.
            worstOverspeed = Math.Max(worstOverspeed, step - dt * GameConstants.MoveSpeed * 2f * 1.25f);

            return clock.Elapsed > TimeSpan.FromSeconds(0.5) || x > 8f;
        }, "half a second of movement");

        Assert.True(frames > 10, $"only {frames} frames");
        Assert.True(stillFrames <= frames / 10, $"{stillFrames} of {frames} frames didn't move");
        Assert.True(worstOverspeed < 0.02f, $"jumped {worstOverspeed:F3} units further than real speed allows");
    }

    [Fact]
    public void FullServer_SaysWhy()
    {
        for (int i = 0; i < GameConstants.MaxPlayers; i++)
            ConnectAndJoin();

        var extra = Connect();
        RunUntil(() => extra.Status == ClientStatus.Rejected, "rejected");
        Assert.Equal(RejectReason.ServerFull, extra.RejectReason);
        Assert.Equal("The server is full.", extra.DisconnectReason);
    }

    [Fact]
    public void ServerShuttingDown_IsReported()
    {
        var client = ConnectAndJoin();
        _transport.Dispose();

        RunUntil(() => client.Status == ClientStatus.Disconnected, "disconnect noticed");
        Assert.Empty(client.Players);
        Assert.Null(client.LocalPlayerId);
    }

    [Fact]
    public void NoServer_ReportsCouldNotConnect()
    {
        int port = _transport.Port;
        _transport.Dispose(); // Nothing is listening on this port now.

        var client = new ArenaClient();
        _clients.Add(client);
        _held[client] = InputFlags.None;
        client.Connect("127.0.0.1", port);

        var clock = Stopwatch.StartNew();
        while (client.Status != ClientStatus.Disconnected && clock.Elapsed < TimeSpan.FromSeconds(15))
        {
            client.Update(0.01f, InputFlags.None);
            Thread.Sleep(10);
        }

        Assert.Equal(ClientStatus.Disconnected, client.Status);
        Assert.Contains("Couldn't reach the server", client.DisconnectReason);
    }

    public void Dispose()
    {
        foreach (var client in _clients)
            client.Dispose();
        _transport.Dispose();
    }
}
