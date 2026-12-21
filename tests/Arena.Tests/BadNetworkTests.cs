using System.Diagnostics;
using System.Net;
using System.Numerics;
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
        // Every input packet repeats the last few inputs, so a lost packet's
        // inputs arrive 33 ms later in the next one, and the server makes up
        // the delay.
        var client = ConnectAndJoin();
        int me = client.LocalPlayerId!.Value;
        RunUntil(() => client.Players.ContainsKey(me), "own position");
        float startX = client.Players[me].X;
        _held[client] = InputFlags.Right;
        RunUntil(() => client.Players[me].X > startX + 0.2f, "movement starts");

        float fromX = client.Players[me].X;
        uint fromTick = client.LatestTick;
        // Two seconds: a late input makes the server pause the player for a tick
        // and catch up later, so over any one second the speed can read 4.83 or
        // 5.17; over two, each pause or catch-up moves it under 2%.
        RunUntil(() => client.LatestTick >= fromTick + 60 || client.Players[me].X > 8.5f, "two seconds of server time");

        float speed = (client.Players[me].X - fromX) * GameConstants.TickRate / (client.LatestTick - fromTick);
        _output.WriteLine($"speed {speed:F2} units/s (full speed is {GameConstants.MoveSpeed})");
        Assert.True(client.LatestTick - fromTick >= 55, "measured too short a time");
        Assert.InRange(speed, GameConstants.MoveSpeed * 0.95f, GameConstants.MoveSpeed * 1.05f);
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

        // Three seconds, back and forth. A set time, not a number of frames:
        // when an input is lost the server pauses the mover for one tick, and
        // those 33 ms can be 2 frames or 15, depending on the machine.
        long starvedBefore = watcher.Interpolation.StarvedFrames;
        float lastX = watcher.SmoothedPlayers[moverId].X;
        int frames = 0, still = 0;
        var end = _clock.Elapsed + TimeSpan.FromSeconds(3);
        while (_clock.Elapsed < end)
        {
            Frame();
            float x = watcher.SmoothedPlayers.TryGetValue(moverId, out var p) ? p.X : lastX;
            if (x > 6f) _held[mover] = InputFlags.Left;
            else if (x < -6f) _held[mover] = InputFlags.Right;
            frames++;
            if (x == lastX) still++;
            lastX = x;
        }

        long starved = watcher.Interpolation.StarvedFrames - starvedBefore;
        _output.WriteLine($"{still} of {frames} frames still, {starved} starved");
        Assert.True(still <= frames / 20, $"{still} of {frames} frames didn't move");
    }

    [Fact]
    public void WithoutPrediction_KeyPressToScreen_TakesAboutPingPlusSmoothingDelay()
    {
        var client = ConnectAndJoin();
        client.PredictionEnabled = false;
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

    [Fact]
    public void WithPrediction_KeyPressToScreen_IsAlmostInstant()
    {
        var client = ConnectAndJoin();
        int me = client.LocalPlayerId!.Value;
        RunUntil(() => client.SmoothedPlayers.ContainsKey(me), "drawn");
        var settle = _clock.Elapsed + TimeSpan.FromSeconds(1);
        while (_clock.Elapsed < settle) Frame();

        var samples = new List<double>();
        for (int i = 0; i < 6; i++)
        {
            var flags = i % 2 == 0 ? InputFlags.Right : InputFlags.Left;
            float startX = client.SmoothedPlayers[me].X;
            var pressed = _clock.Elapsed;
            _held[client] = flags;
            RunUntil(() => Math.Abs(client.SmoothedPlayers[me].X - startX) > 0.0001f, "own player starts moving on screen");
            samples.Add((_clock.Elapsed - pressed).TotalMilliseconds);

            // Let go and wait a moment before the next press.
            _held[client] = InputFlags.None;
            var pause = _clock.Elapsed + TimeSpan.FromMilliseconds(300);
            while (_clock.Elapsed < pause) Frame();
        }

        // Expected: up to 33 ms until the next input tick, then the very next
        // frame draws the start of that step. No round trip.
        _output.WriteLine($"key press to screen: {string.Join(", ", samples.Select(ms => $"{ms:F0}"))} ms");
        Assert.All(samples, ms => Assert.InRange(ms, 0, 60));
    }

    [Fact]
    public void Prediction_AgreesWithTheServer_DespiteLossAndJitter()
    {
        var client = ConnectAndJoin();
        int me = client.LocalPlayerId!.Value;
        RunUntil(() => client.Prediction.HasPosition, "first server position");

        // Five seconds of changing direction, bumping into walls on the way.
        InputFlags[] pattern =
        [
            InputFlags.Right, InputFlags.Right | InputFlags.Up, InputFlags.Up, InputFlags.Left,
            InputFlags.Down | InputFlags.Left, InputFlags.None, InputFlags.Down, InputFlags.Right,
            InputFlags.Up | InputFlags.Left, InputFlags.Right,
        ];
        var largestDrawJump = 0f;
        var lastDrawn = client.SmoothedPlayers.TryGetValue(me, out var p0) ? p0 : client.Prediction.Position;
        var deadline = _clock.Elapsed + TimeSpan.FromSeconds(5);
        while (_clock.Elapsed < deadline)
        {
            int phase = (int)(_clock.Elapsed.TotalSeconds * 2) % pattern.Length;
            _held[client] = pattern[phase];
            Frame();
            if (client.SmoothedPlayers.TryGetValue(me, out var drawn))
            {
                largestDrawJump = Math.Max(largestDrawJump, Vector2.Distance(drawn, lastDrawn));
                lastDrawn = drawn;
            }
        }

        // Stop and let the server catch up: it must end exactly where we think we are.
        _held[client] = InputFlags.None;
        var settle = _clock.Elapsed + TimeSpan.FromSeconds(1);
        while (_clock.Elapsed < settle) Frame();

        _output.WriteLine($"corrections {client.Prediction.Corrections}, largest {client.Prediction.LargestCorrection:F3}, " +
                          $"largest frame-to-frame move on screen {largestDrawJump:F3}, " +
                          $"server dropped {_server.World.Players.Single().InputsDropped} inputs");
        Assert.True(client.Prediction.Corrections <= 2, $"{client.Prediction.Corrections} corrections");
        Assert.Equal(client.Players[me], client.Prediction.Position);

        // One tick of movement is 0.167; a frame should never show more than that.
        Assert.True(largestDrawJump <= GameConstants.MoveSpeed * GameConstants.TickDelta + 0.01f, $"jumped {largestDrawJump}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShootingAMovingTarget_HitsWhatYouSee_OnlyWithLagCompensation(bool lagCompensation)
    {
        _server.World.LagCompensation = lagCompensation;
        _server.World.ShotDamage = 0; // Target practice: measure hits without the target dying.
        var shooter = ConnectAndJoin();
        var target = ConnectAndJoin();
        int shooterId = shooter.LocalPlayerId!.Value;
        int targetId = target.LocalPlayerId!.Value;
        RunUntil(() => shooter.SmoothedPlayers.ContainsKey(targetId) && target.Players.ContainsKey(targetId), "both visible");

        // The target runs up and down across the shooter's line of fire, and
        // the shooter aims exactly at the target as drawn on its own screen.
        var aim = Vector2.UnitX;
        var deadline = _clock.Elapsed + TimeSpan.FromSeconds(6);
        while (_clock.Elapsed < deadline)
        {
            if (target.Players.TryGetValue(targetId, out var t))
            {
                if (t.Y > 4f) _held[target] = InputFlags.Down;
                else if (t.Y < -4f || _held[target] == InputFlags.None) _held[target] = InputFlags.Up;
            }

            bool targetVisible = shooter.SmoothedPlayers.TryGetValue(targetId, out var seen) &&
                                 shooter.Health.TryGetValue(targetId, out int health) && health > 0;
            if (targetVisible && shooter.SmoothedPlayers.TryGetValue(shooterId, out var me))
                aim = Vector2.Normalize(seen - me);
            _held[shooter] = targetVisible ? InputFlags.Fire : InputFlags.None;

            FrameAiming(shooter, aim);
        }

        // Stop firing and wait for the last verdicts to come back.
        _held[shooter] = InputFlags.None;
        var settle = _clock.Elapsed + TimeSpan.FromSeconds(1);
        while (_clock.Elapsed < settle) FrameAiming(shooter, aim);

        double rate = shooter.HitsConfirmed / (double)shooter.ShotsFired;
        _output.WriteLine($"lag compensation {(lagCompensation ? "on" : "off")}: {shooter.HitsConfirmed} of {shooter.ShotsFired} shots hit ({rate:P0}), " +
                          $"target killed {_server.World.Players.Single(p => p.Id == targetId).Deaths} times");
        Assert.True(shooter.ShotsFired >= 10, $"only {shooter.ShotsFired} shots");
        if (lagCompensation)
            Assert.True(rate >= 0.9, $"only {rate:P0} hit");
        else
            Assert.True(rate <= 0.5, $"{rate:P0} hit even without compensation");
    }

    /// <summary>Like <see cref="Frame"/>, but passes an aim direction to one client.</summary>
    private void FrameAiming(ArenaClient aiming, Vector2 aim)
    {
        var now = _clock.Elapsed;
        float dt = (float)(now - _last).TotalSeconds;
        _last = now;

        _transport.Poll();
        _server.Update(_ticker.Advance(dt));
        foreach (var client in _clients)
            client.Update(dt, _held[client], client == aiming ? aim : Vector2.UnitX);
        Thread.Sleep(2);
    }

    public void Dispose()
    {
        foreach (var client in _clients)
            client.Dispose();
        _proxy.Dispose();
        _transport.Dispose();
    }
}
