using System.Numerics;
using Arena.Shared;

namespace Arena.Server;

/// <summary>One connected player, as the server sees them.</summary>
public sealed class Player(int id, Vector2 position)
{
    public int Id { get; } = id;
    public Vector2 Position { get; internal set; } = position;

    /// <summary>The most recent keys this player reported holding.</summary>
    public InputFlags Input { get; internal set; }

    /// <summary>Sequence number of that input. Clients start at 1, so 0 means none yet.</summary>
    public uint LastInputSequence { get; internal set; }
}

/// <summary>
/// The real game state. Only the server changes it; clients just send input
/// and draw what the server tells them.
/// </summary>
public sealed class World
{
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
    /// Records a player's input. Returns false, changing nothing, for an
    /// unknown player or an input older than one already applied (UDP can
    /// deliver packets late or out of order). Unknown key bits are dropped.
    /// </summary>
    public bool SetInput(int id, uint sequence, InputFlags input)
    {
        if (!_players.TryGetValue(id, out var player))
            return false;

        if (sequence <= player.LastInputSequence)
            return false;

        const InputFlags known = InputFlags.Up | InputFlags.Down | InputFlags.Left | InputFlags.Right;
        player.Input = input & known;
        player.LastInputSequence = sequence;
        return true;
    }

    /// <summary>Advances the game by one fixed step.</summary>
    public void Step()
    {
        foreach (var player in _players.Values)
            player.Position = Movement.Step(player.Position, player.Input, GameConstants.TickDelta);

        Tick++;
    }
}
