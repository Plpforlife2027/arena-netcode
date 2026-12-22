using System.Diagnostics;
using System.Numerics;
using Arena.Client;
using Arena.Shared;
using Arena.Shared.Protocol;

namespace Arena.LoadTest;

/// <summary>
/// A player without a screen. It uses the same client code as the Unity game,
/// runs around, and shoots at the nearest player it sees, while noting when
/// each update from the server arrives.
/// </summary>
public sealed class Bot : IDisposable
{
    private readonly Random _random;
    private InputFlags _direction = InputFlags.Right;
    private double _nextTurn;
    private double _lastUpdateAt;
    private uint _startTick;
    private double _startedAt;
    private long _starvedAtStart, _framesAtStart;
    private long _frames;
    private bool _measuring;

    public Bot(int seed)
    {
        _random = new Random(seed);
        Client.WorldUpdated += OnWorldUpdated;
        Client.MatchEnded += results => Results = results;
    }

    public ArenaClient Client { get; } = new();

    /// <summary>The last match's results, once one ends.</summary>
    public MatchResults? Results { get; private set; }

    /// <summary>Milliseconds between one update and the next, while measuring.</summary>
    public List<double> Gaps { get; } = [];

    /// <summary>Server ticks heard of per second, over the whole time measured; 30 is full speed.</summary>
    public double TicksPerSecond { get; private set; }

    /// <summary>Share of frames with no newer position to move others towards: they stand still on screen.</summary>
    public double StarvedShare => _frames == _framesAtStart ? 0 :
        (Client.Interpolation.StarvedFrames - _starvedAtStart) / (double)(_frames - _framesAtStart);

    public void StartMeasuring()
    {
        Gaps.Clear();
        _startTick = Client.LatestTick;
        _startedAt = Now;
        _starvedAtStart = Client.Interpolation.StarvedFrames;
        _framesAtStart = _frames;
        _measuring = true;
    }

    /// <summary>Also counts the silence since the last update, or a server that stopped answering would look fine.</summary>
    public void StopMeasuring()
    {
        if (!_measuring)
            return;
        _measuring = false;
        Gaps.Add(Now - _lastUpdateAt);
        Gaps.Sort();
        TicksPerSecond = (Client.LatestTick - _startTick) / ((Now - _startedAt) / 1000);
    }

    /// <summary>One frame: decide what to do, then let the client do its work.</summary>
    public void Frame(float dt)
    {
        _frames++;
        if (Now >= _nextTurn)
        {
            _direction = (InputFlags)0;
            _direction |= _random.Next(3) switch { 0 => InputFlags.Left, 1 => InputFlags.Right, _ => InputFlags.None };
            _direction |= _random.Next(3) switch { 0 => InputFlags.Up, 1 => InputFlags.Down, _ => InputFlags.None };
            _nextTurn = Now + _random.Next(300, 1200);
        }

        var keys = _direction;
        var aim = Vector2.UnitX;
        if (Client.LocalPlayerId is int me && Client.SmoothedPlayers.TryGetValue(me, out var from))
        {
            float nearest = float.MaxValue;
            foreach (var (id, position) in Client.SmoothedPlayers)
            {
                float distance = Vector2.Distance(position, from);
                if (id == me || distance < 0.01f || distance >= nearest || !Client.DrawnHealth.TryGetValue(id, out int health) || health <= 0)
                    continue;
                nearest = distance;
                aim = Vector2.Normalize(position - from);
                keys |= InputFlags.Fire;
            }
        }
        Client.Update(dt, keys, aim);
    }

    private void OnWorldUpdated()
    {
        double now = Now;
        if (_measuring)
            Gaps.Add(now - _lastUpdateAt);
        _lastUpdateAt = now;
    }

    private static double Now => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    public void Dispose() => Client.Dispose();
}
