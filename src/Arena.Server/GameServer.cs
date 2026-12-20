using Arena.Shared;
using Arena.Shared.Protocol;

namespace Arena.Server;

/// <summary>
/// Connects network events to the game: who has joined, what input they
/// sent, and what everyone should be told. Knows nothing about sockets.
/// </summary>
public sealed class GameServer(World world, ITransport transport, Action<string>? log = null)
{
    /// <summary>Malformed packets allowed before a connection is kicked.</summary>
    public const int MaxBadPackets = 10;

    /// <summary>Ticks a connection may stay connected without joining (5 seconds).</summary>
    public const int JoinTimeoutTicks = GameConstants.TickRate * 5;

    private sealed class Connection(long connectedAtTick)
    {
        public long ConnectedAtTick { get; } = connectedAtTick;
        public int? PlayerId { get; set; }
        public int BadPackets { get; set; }
    }

    private readonly Dictionary<int, Connection> _connections = new();
    private readonly Action<string> _log = log ?? (_ => { });

    public World World => world;
    public int ConnectionCount => _connections.Count;

    public void OnConnected(int connectionId)
    {
        _connections[connectionId] = new Connection(world.Tick);
    }

    public void OnDisconnected(int connectionId)
    {
        if (!_connections.Remove(connectionId, out var connection) || connection.PlayerId is not int playerId)
            return;

        world.RemovePlayer(playerId);
        _log($"player {playerId} left");
        Broadcast(Packets.Encode(new PlayerLeft(playerId)), Delivery.Reliable);
    }

    public void OnReceive(int connectionId, ReadOnlySpan<byte> data)
    {
        if (!_connections.TryGetValue(connectionId, out var connection))
            return;

        if (!Packets.TryDecode(data, out var message))
        {
            CountBadPacket(connectionId, connection, "malformed packet");
            return;
        }

        switch (message)
        {
            case JoinRequest join:
                HandleJoin(connectionId, connection, join);
                break;

            case InputMessage input when connection.PlayerId is int playerId:
                // Oldest first, so they queue in order. Ones already received are skipped.
                for (int i = input.Inputs.Count - 1; i >= 0; i--)
                    world.QueueInput(playerId, input.Sequence - (uint)i, input.Inputs[i]);
                break;

            case InputMessage:
                // Input before joining: harmless, probably just a race. Ignore.
                break;

            default:
                // A client sending server-only messages is misbehaving.
                CountBadPacket(connectionId, connection, $"unexpected {message!.Type}");
                break;
        }
    }

    /// <summary>Runs game steps, then tells every joined client about shots and where everyone is.</summary>
    public void Update(int steps)
    {
        if (steps <= 0)
            return;

        for (int i = 0; i < steps; i++)
            world.Step();

        KickClientsThatNeverJoined();

        // Shots are rare and each one matters to someone, so they go reliably.
        foreach (var shot in world.TakeShots())
        {
            var message = new Shot((uint)shot.Tick, shot.ShooterId, shot.From, shot.To, shot.HitPlayerId);
            Broadcast(Packets.Encode(message), Delivery.Reliable);
            if (shot.HitPlayerId != 0)
                _log($"player {shot.ShooterId} hit player {shot.HitPlayerId}");
        }

        var players = world.Players
            .Select(p => new PlayerState(p.Id, p.Position, p.LastInputSequence,
                (byte)p.Health, (ushort)Math.Min(p.Kills, ushort.MaxValue)))
            .ToArray();
        Broadcast(Packets.Encode(new WorldUpdate((uint)world.Tick, players)), Delivery.LatestOnly);
    }

    private void HandleJoin(int connectionId, Connection connection, JoinRequest join)
    {
        if (connection.PlayerId is not null)
            return; // Already joined; a repeated request is ignored.

        if (join.ProtocolVersion != Packets.ProtocolVersion)
        {
            Reject(connectionId, RejectReason.WrongVersion);
            return;
        }

        var player = world.AddPlayer();
        if (player is null)
        {
            Reject(connectionId, RejectReason.ServerFull);
            return;
        }

        connection.PlayerId = player.Id;
        _log($"player {player.Id} joined (connection {connectionId})");
        transport.Send(connectionId, Packets.Encode(new Welcome(player.Id, GameConstants.TickRate)), Delivery.Reliable);
    }

    private void Reject(int connectionId, RejectReason reason)
    {
        _log($"connection {connectionId} rejected: {reason}");
        _connections.Remove(connectionId);
        transport.Disconnect(connectionId, Packets.Encode(new JoinRejected(reason)));
    }

    private void CountBadPacket(int connectionId, Connection connection, string why)
    {
        connection.BadPackets++;
        if (connection.BadPackets < MaxBadPackets)
            return;

        _log($"connection {connectionId} kicked after {MaxBadPackets} bad packets ({why})");
        Kick(connectionId);
    }

    private void KickClientsThatNeverJoined()
    {
        var stale = _connections
            .Where(c => c.Value.PlayerId is null && world.Tick - c.Value.ConnectedAtTick >= JoinTimeoutTicks)
            .Select(c => c.Key)
            .ToList();

        foreach (int connectionId in stale)
        {
            _log($"connection {connectionId} kicked: never joined");
            Kick(connectionId);
        }
    }

    private void Kick(int connectionId)
    {
        // Remove the player now. If the transport reports this disconnect
        // back later, OnDisconnected finds no connection and does nothing.
        OnDisconnected(connectionId);
        _connections.Remove(connectionId);
        transport.Disconnect(connectionId);
    }

    private void Broadcast(byte[] data, Delivery delivery)
    {
        foreach (var (connectionId, connection) in _connections)
        {
            if (connection.PlayerId is not null)
                transport.Send(connectionId, data, delivery);
        }
    }
}
