using System.Numerics;
using Arena.Shared;

namespace Arena.Server;

/// <summary>One connected player, as the server sees them.</summary>
public sealed class Player(int id, Vector2 position)
{
    internal readonly Queue<(uint Sequence, InputFlags Input)> PendingInputs = new();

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
}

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

    private const InputFlags KnownKeys = InputFlags.Up | InputFlags.Down | InputFlags.Left | InputFlags.Right;

    private static readonly Vector2[] SpawnPoints =
    [
        new(-6f, 0f),
        new(6f, 0f),
        new(0f, 3f),
        new(0f, -3f),
    ];

    private readonly Dictionary<int, Player> _players = new();
    private int _nextId = 1;

    public long Tick { get; private set; }
    public IReadOnlyCollection<Player> Players => _players.Values;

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
    /// Queues one tick's worth of input. Returns false, changing nothing, for an
    /// unknown player or an input already received (clients resend recent inputs
    /// in case some are lost, and UDP can deliver late or out of order).
    /// Unknown key bits are dropped.
    /// </summary>
    public bool QueueInput(int id, uint sequence, InputFlags input)
    {
        if (!_players.TryGetValue(id, out var player))
            return false;

        if (sequence <= player.LastReceivedSequence)
            return false;

        player.PendingInputs.Enqueue((sequence, input & KnownKeys));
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

    /// <summary>Advances the game by one fixed step.</summary>
    public void Step()
    {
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

        Tick++;
    }

    private static bool ApplyNextInput(Player player)
    {
        if (!player.PendingInputs.TryDequeue(out var next))
            return false;

        player.Input = next.Input;
        player.LastInputSequence = next.Sequence;
        player.Position = Movement.Step(player.Position, next.Input, GameConstants.TickDelta);
        return true;
    }
}
