using System.Diagnostics;
using System.Net;
using Arena.Client;
using Arena.LagProxy;
using Arena.Server;
using Arena.Shared;
using Xunit.Abstractions;

namespace Arena.Tests;

/// <summary>
/// The real server and client, with the lag proxy between them making the
/// connection behave like a mediocre internet one.
/// </summary>
[Collection(RealNetworkCollection.Name)]
public sealed class BadNetworkTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly LiteNetTransport _transport = new();
    private readonly GameServer _server;
    private readonly UdpLagProxy _proxy;
    private readonly FixedTicker _ticker = new(GameConstants.TickDelta);
    private readonly List<ArenaClient> _clients = [];
    private readonly Dictionary<ArenaClient, InputFlags> _held = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _last;

    // 100 ms ping, ±10 ms jitter, 5% of packets lost each way.
    private static readonly LagSettings Mediocre = new(PingMs: 100, JitterMs: 10, LossPercent: 5);

    public BadNetworkTests(ITestOutputHelper output)
    {
        _output = output;
        _server = new GameServer(new World(), _transport);
        _transport.Attach(_server);
        _transport.Start(0);
        _proxy = new UdpLagProxy(new IPEndPoint(IPAddress.Loopback, _transport.Port), Mediocre, seed: 7);
        _proxy.Start();
    }

    private ArenaClient ConnectAndJoin(UdpLagProxy? via = null)
    {
        var client = new ArenaClient();
        _clients.Add(client);
        _held[client] = InputFlags.None;
        client.Connect("127.0.0.1", (via ?? _proxy).Port);
        RunUntil(() => client.Status == ClientStatus.Joined, "joined through the proxy");
        return client;
    }

    /// <summary>One frame of server and clients, at real speed.</summary>
    private void Frame()
    {
        var now = _clock.Elapsed;
        float dt = (float)(now - _last).TotalSeconds;
        _last = now;

        _transport.Poll();
        _server.Update(_ticker.Advance(dt));
        foreach (var client in _clients)
            client.Update(dt, _held[client]);
        Thread.Sleep(2);
    }

    private void RunUntil(Func<bool> condition, string what, double seconds = 10)
    {
        var deadline = _clock.Elapsed + TimeSpan.FromSeconds(seconds);
        while (_clock.Elapsed < deadline)
        {
            Frame();
            if (condition())
                return;
        }

        Assert.Fail($"Timed out waiting for: {what}");
    }

    [Fact]
    public void JoiningAndMoving_StillWork()
    {
        var client = ConnectAndJoin();
        int me = client.LocalPlayerId!.Value;
        RunUntil(() => client.Players.ContainsKey(me), "own position");
        float startX = client.Players[me].X;

        _held[client] = InputFlags.Right;
        RunUntil(() => client.Players[me].X > startX + 2f, "moved 2 units");
    }

    [Fact]
    public void ReportedPing_MatchesTheAddedLag()
    {
        // Without loss: a lost ping packet can make LiteNetLib briefly report a
        // much higher round trip, and this test is about the number shown.
        using var steady = new UdpLagProxy(new IPEndPoint(IPAddress.Loopback, _transport.Port), new LagSettings(PingMs: 100));
        steady.Start();
        var client = ConnectAndJoin(steady);
        RunUntil(() => client.PingMs > 0, "a ping measurement");
        var deadline = _clock.Elapsed + TimeSpan.FromSeconds(3);
        while (_clock.Elapsed < deadline) Frame(); // Let LiteNetLib average a few.

        _output.WriteLine($"ping {client.PingMs} ms");
        Assert.InRange(client.PingMs, 80, 140);
    }

    [Fact]
    public void LostInputs_BarelySlowAPlayerDown()
    {
        // The server keeps using the last keys it heard, so a lost input
        // packet doesn't stop the player: the next one comes 33 ms later.
        var client = ConnectAndJoin();
        int me = client.LocalPlayerId!.Value;
        RunUntil(() => client.Players.ContainsKey(me), "own position");
        float startX = client.Players[me].X;
        _held[client] = InputFlags.Right;
        RunUntil(() => client.Players[me].X > startX + 0.2f, "movement starts");

        float fromX = client.Players[me].X;
        uint fromTick = client.LatestTick;
        RunUntil(() => client.LatestTick >= fromTick + 30 && client.Players[me].X < 9f, "one second of server time");

        float speed = (client.Players[me].X - fromX) * GameConstants.TickRate / (client.LatestTick - fromTick);
        _output.WriteLine($"speed {speed:F2} units/s (full speed is {GameConstants.MoveSpeed})");
        Assert.InRange(speed, GameConstants.MoveSpeed * 0.95f, GameConstants.MoveSpeed * 1.01f);
    }

    [Fact]
    public void OtherPlayer_StillLooksSmooth()
    {
        var mover = ConnectAndJoin();
        var watcher = ConnectAndJoin();
        int moverId = mover.LocalPlayerId!.Value;
        RunUntil(() => watcher.SmoothedPlayers.ContainsKey(moverId), "watcher draws the mover");

        _held[mover] = InputFlags.Right;
        float startX = watcher.SmoothedPlayers[moverId].X;
        RunUntil(() => watcher.SmoothedPlayers[moverId].X > startX + 0.5f, "mover visibly moving");

        long starvedBefore = watcher.Interpolation.StarvedFrames;
        float lastX = watcher.SmoothedPlayers[moverId].X;
        int frames = 0, still = 0;
        RunUntil(() =>
        {
            float x = watcher.SmoothedPlayers.TryGetValue(moverId, out var p) ? p.X : lastX;
            frames++;
            if (x == lastX) still++;
            lastX = x;
            return frames >= 200 || x > 9f;
        }, "200 frames of movement");

        long starved = watcher.Interpolation.StarvedFrames - starvedBefore;
        _output.WriteLine($"{still} of {frames} frames still, {starved} starved");
        Assert.True(still <= frames / 20, $"{still} of {frames} frames didn't move");
    }

    [Fact]
    public void KeyPressToScreen_TakesAboutPingPlusSmoothingDelay()
    {
        var client = ConnectAndJoin();
        int me = client.LocalPlayerId!.Value;
        RunUntil(() => client.SmoothedPlayers.ContainsKey(me), "drawn");
        var settle = _clock.Elapsed + TimeSpan.FromSeconds(1);
        while (_clock.Elapsed < settle) Frame();

        float startX = client.SmoothedPlayers[me].X;
        var pressed = _clock.Elapsed;
        _held[client] = InputFlags.Right;
        RunUntil(() => client.SmoothedPlayers[me].X > startX, "own player starts moving on screen");
        double ms = (_clock.Elapsed - pressed).TotalMilliseconds;

        // Expected: up to 33 ms until the input is sent, 50 ms there, up to
        // 33 ms until the server's next tick, 50 ms back, then 100 ms of smoothing.
        _output.WriteLine($"key press to screen: {ms:F0} ms");
        Assert.InRange(ms, 180, 330);
    }

    public void Dispose()
    {
        foreach (var client in _clients)
            client.Dispose();
        _proxy.Dispose();
        _transport.Dispose();
    }
}
