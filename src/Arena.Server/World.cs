using System.Numerics;
using Arena.Shared;

namespace Arena.Server;

/// <summary>One connected player, as the server sees them.</summary>
public sealed class Player(int id, Vector2 position)
{
    internal readonly Queue<(uint Sequence, PlayerInput Input)> PendingInputs = new();

    public int Id { get; } = id;
    public Vector2 Position { get; internal set; } = position;

    /// <summary>The keys used for the most recent step.</summary>
    public InputFlags Input { get; internal set; }

    /// <summary>
    /// Sequence number of the newest input the server has applied. Clients start
    /// at 1, so 0 means none yet. Clients use this to know which of their own
    /// inputs are already included in the position the server sends back.
    /// </summary>
    public uint LastInputSequence { get; internal set; }

    /// <summary>Sequence number of the newest input received (applied or still waiting).</summary>
    public uint LastReceivedSequence { get; internal set; }

    /// <summary>Inputs received but not applied yet.</summary>
    public int QueuedInputs => PendingInputs.Count;

    /// <summary>Ticks this player has fallen behind because their input arrived late. They may catch up on these.</summary>
    public int CatchUpTicks { get; internal set; }

    /// <summary>Inputs thrown away because too many were waiting (a client sending too fast).</summary>
    public long InputsDropped { get; internal set; }

    public int Health { get; internal set; } = Combat.MaxHealth;
    public bool IsAlive => Health > 0;
    public int Kills { get; internal set; }
    public int Deaths { get; internal set; }

    /// <summary>Tick at which a dead player comes back.</summary>
    public long RespawnAtTick { get; internal set; }

    /// <summary>Sequence number of the input that fired the last shot, for the cooldown.</summary>
    public uint LastShotSequence { get; internal set; }
}

/// <summary>A shot the server worked out, for telling clients about it.</summary>
public readonly record struct ShotResult(long Tick, int ShooterId, Vector2 From, Vector2 To, int HitPlayerId);

/// <summary>
/// The real game state. Only the server changes it; clients just send input
/// and draw what the server tells them.
/// </summary>
/// <remarks>
/// Each input a client sends stands for exactly one tick of movement, and the
/// server applies them one per tick, in order. That makes the server's result
/// match the client's own prediction exactly, even when packets arrive late
/// or bunched up: a late input only shifts <i>when</i> it is applied, not what
/// it does.
/// </remarks>
public sealed class World
{
    /// <summary>Inputs that may wait in a player's queue (200 ms). Older ones are dropped beyond this.</summary>
    public const int MaxQueuedInputs = 6;

    /// <summary>Ticks a starved player may later make up by applying two inputs in one tick (200 ms).</summary>
    public const int MaxCatchUpTicks = 6;

    private const InputFlags KnownKeys = InputFlags.Up | InputFlags.Down | InputFlags.Left | InputFlags.Right | InputFlags.Fire;

    private static readonly Vector2[] SpawnPoints =
    [
        new(-6f, 0f),
        new(6f, 0f),
        new(0f, 3f),
        new(0f, -3f),
    ];

    private readonly Dictionary<int, Player> _players = new();
    private readonly PositionHistory _history = new(Combat.MaxRewindTicks + 2);
    private readonly List<ShotResult> _shots = [];
    private readonly List<(Player Shooter, Player Victim)> _hitsThisTick = [];
    private int _nextId = 1;

    public long Tick { get; private set; }
    public IReadOnlyCollection<Player> Players => _players.Values;

    /// <summary>
    /// Check shots against where targets were on the shooter's screen (on), or
    /// where they are on the server right now (off, to show the difference).
    /// </summary>
    public bool LagCompensation { get; set; } = true;

    /// <summary>Damage per hit. 0 makes a target-practice mode where hits register but nobody dies.</summary>
    public int ShotDamage { get; set; } = Combat.ShotDamage;

    /// <summary>Off between matches, while the results are shown: fire inputs do nothing.</summary>
    public bool ShootingAllowed { get; set; } = true;

    /// <summary>Shots fired since the last <see cref="TakeShots"/>.</summary>
    public IReadOnlyList<ShotResult> PendingShots => _shots;

    /// <summary>Adds a player, or returns null when the arena is full.</summary>
    public Player? AddPlayer()
    {
        if (_players.Count >= GameConstants.MaxPlayers)
            return null;

        int id = _nextId++;
        var player = new Player(id, SpawnPoints[_players.Count % SpawnPoints.Length]);
        _players.Add(id, player);
        return player;
    }

    public bool RemovePlayer(int id) => _players.Remove(id);

    /// <summary>
    /// A fresh start for a new match: scores back to zero, everyone at full
    /// health, and the dead back in the game now. Living players stay where
    /// they are, so nobody's screen jumps.
    /// </summary>
    public void ResetForNewMatch()
    {
        _hitsThisTick.Clear();
        foreach (var player in _players.Values)
        {
            if (!player.IsAlive)
                Respawn(player);
            player.Health = Combat.MaxHealth;
            player.Kills = 0;
            player.Deaths = 0;
        }
    }

    /// <summary>Queues one tick of keys only (no shooting).</summary>
    public bool QueueInput(int id, uint sequence, InputFlags keys) => QueueInput(id, sequence, new PlayerInput(keys));

    /// <summary>
    /// Queues one tick's worth of input. Returns false, changing nothing, for an
    /// unknown player or an input already received (clients resend recent inputs
    /// in case some are lost, and UDP can deliver late or out of order).
    /// Unknown key bits are dropped.
    /// </summary>
    public bool QueueInput(int id, uint sequence, PlayerInput input)
    {
        if (!_players.TryGetValue(id, out var player))
            return false;

        if (sequence <= player.LastReceivedSequence)
            return false;

        player.PendingInputs.Enqueue((sequence, new PlayerInput(input.Keys & KnownKeys, input.Aim, input.ViewTime)));
        player.LastReceivedSequence = sequence;

        // A client that sends faster than the tick rate only fills its queue;
        // it can't make the server move it faster.
        while (player.PendingInputs.Count > MaxQueuedInputs)
        {
            player.PendingInputs.Dequeue();
            player.InputsDropped++;
        }

        return true;
    }

    /// <summary>Returns and forgets the shots fired since the last call.</summary>
    public List<ShotResult> TakeShots()
    {
        var shots = new List<ShotResult>(_shots);
        _shots.Clear();
        return shots;
    }

    /// <summary>Advances the game by one fixed step.</summary>
    public void Step()
    {
        if (_history.Count == 0)
            _history.Record(Tick, _players.Values);

        foreach (var player in _players.Values)
        {
            if (!player.IsAlive && Tick >= player.RespawnAtTick)
                Respawn(player);
        }

        foreach (var player in _players.Values)
        {
            if (!ApplyNextInput(player))
            {
                // No input arrived in time. Stand still rather than guess, and
                // remember the missed tick so the late input can be made up.
                player.CatchUpTicks = Math.Min(player.CatchUpTicks + 1, MaxCatchUpTicks);
                continue;
            }

            // Inputs are piling up because some arrived late: apply one extra,
            // but only to make up ticks missed earlier, so nobody moves faster
            // than one input per tick overall. One input is always left
            // waiting: with it in reserve, the next slightly late packet
            // doesn't make the player stop for a tick, which other players
            // would see as a stutter. (This costs others 33 ms of delay, but
            // not the player themself, who sees their own prediction.)
            if (player.CatchUpTicks > 0 && player.PendingInputs.Count > 1 && ApplyNextInput(player))
                player.CatchUpTicks--;
        }

        ApplyHits();
        Tick++;
        _history.Record(Tick, _players.Values);
    }

    private bool ApplyNextInput(Player player)
    {
        if (!player.PendingInputs.TryDequeue(out var next))
            return false;

        var (sequence, input) = next;
        player.Input = input.Keys;
        player.LastInputSequence = sequence;

        // Dead players' inputs are still used up, one per tick, so the queue and
        // the client's prediction stay in step; they just don't do anything.
        if (!player.IsAlive)
            return true;

        // The shot leaves from where the player stood when they pressed fire,
        // which is where their own (predicted) screen showed them.
        var origin = player.Position;
        player.Position = Movement.Step(player.Position, input.Keys, GameConstants.TickDelta);

        if (input.Fire && ShootingAllowed && (player.LastShotSequence == 0 || sequence >= player.LastShotSequence + Combat.FireCooldownTicks))
        {
            player.LastShotSequence = sequence;
            Fire(player, origin, input);
        }

        return true;
    }

    private void Fire(Player shooter, Vector2 origin, PlayerInput input)
    {
        var direction = input.AimDirection;

        // Lag compensation: look at targets as they were at the moment the
        // shooter was seeing. Clamped, so nobody can claim to have fired at the
        // distant past (or the future).
        double viewTick = LagCompensation
            ? Math.Clamp(input.ViewTick, Tick - Combat.MaxRewindTicks, Tick)
            : Tick;

        Player? victim = null;
        float nearest = Combat.ShotRange;
        foreach (var target in _players.Values)
        {
            if (target == shooter || !target.IsAlive)
                continue;

            if (!_history.TryGetPosition(target.Id, viewTick, out var seenAt))
                continue;

            if (Combat.HitDistance(origin, direction, seenAt, GameConstants.PlayerRadius) is float distance && distance < nearest)
            {
                nearest = distance;
                victim = target;
            }
        }

        _shots.Add(new ShotResult(Tick, shooter.Id, origin, origin + direction * nearest, victim?.Id ?? 0));
        if (victim is not null)
            _hitsThisTick.Add((shooter, victim));
    }

    /// <summary>
    /// Damage is dealt after everyone's input for the tick, so two players who
    /// shoot each other in the same tick both land their shots, whoever the
    /// server happened to process first.
    /// </summary>
    private void ApplyHits()
    {
        foreach (var (shooter, victim) in _hitsThisTick)
        {
            if (!victim.IsAlive)
                continue; // Already finished off by an earlier hit this tick.

            victim.Health = Math.Max(0, victim.Health - ShotDamage);
            if (victim.IsAlive)
                continue;

            victim.Deaths++;
            victim.RespawnAtTick = Tick + Combat.RespawnTicks;
            shooter.Kills++;
        }

        _hitsThisTick.Clear();
    }

    private void Respawn(Player player)
    {
        // The spawn point farthest from everyone still playing.
        var best = SpawnPoints[0];
        float bestDistance = -1f;
        foreach (var spawn in SpawnPoints)
        {
            float closest = float.MaxValue;
            foreach (var other in _players.Values)
            {
                if (other != player && other.IsAlive)
                    closest = Math.Min(closest, Vector2.Distance(spawn, other.Position));
            }

            if (closest > bestDistance)
            {
                bestDistance = closest;
                best = spawn;
            }
        }

        player.Position = best;
        player.Health = Combat.MaxHealth;
    }

    /// <summary>The last few ticks of everyone's position, for rewinding when checking shots.</summary>
    private sealed class PositionHistory(int capacity)
    {
        private readonly Queue<(long Tick, Dictionary<int, (Vector2 Position, bool Alive)> Players)> _ticks = new();

        public int Count => _ticks.Count;

        public void Record(long tick, IEnumerable<Player> players)
        {
            var snapshot = new Dictionary<int, (Vector2, bool)>();
            foreach (var p in players)
                snapshot[p.Id] = (p.Position, p.IsAlive);

            _ticks.Enqueue((tick, snapshot));
            while (_ticks.Count > capacity)
                _ticks.Dequeue();
        }

        /// <summary>
        /// Where a player was at a moment between ticks, blended the same way
        /// clients blend between updates when drawing. False if they weren't
        /// there and alive at both ends.
        /// </summary>
        public bool TryGetPosition(int id, double tick, out Vector2 position)
        {
            position = default;
            (long Tick, Dictionary<int, (Vector2 Position, bool Alive)> Players)? before = null, after = null;
            foreach (var entry in _ticks)
            {
                if (entry.Tick <= tick) before = entry;
                if (entry.Tick >= tick) { after = entry; break; }
            }

            before ??= after;
            after ??= before;
            if (before is null || after is null)
                return false;

            if (!before.Value.Players.TryGetValue(id, out var from) || !after.Value.Players.TryGetValue(id, out var to) ||
                !from.Alive || !to.Alive)
                return false;

            float t = after.Value.Tick == before.Value.Tick
                ? 0f
                : (float)((tick - before.Value.Tick) / (after.Value.Tick - before.Value.Tick));
            position = Vector2.Lerp(from.Position, to.Position, t);
            return true;
        }
    }
}
