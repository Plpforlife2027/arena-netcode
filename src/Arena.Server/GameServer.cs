using Arena.Shared;
using Arena.Shared.Auth;
using Arena.Shared.Protocol;

namespace Arena.Server;

/// <summary>
/// Connects network events to the game: who has joined, what input they
/// sent, and what everyone should be told. Knows nothing about sockets.
/// </summary>
public sealed class GameServer(
    World world,
    ITransport transport,
    Action<string>? log = null,
    JoinRules? rules = null,
    MatchRules? matchRules = null,
    IMatchReporter? reporter = null)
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

        /// <summary>Set for logged-in players; null for guests and before joining.</summary>
        public int? AccountId { get; set; }
        public PlayerInfo? Info { get; set; }
    }

    private readonly Dictionary<int, Connection> _connections = new();
    private readonly Action<string> _log = log ?? (_ => { });
    private readonly JoinRules _rules = rules ?? JoinRules.GuestsOnly;
    private readonly MatchDirector _match = new(world, matchRules);

    public MatchDirector Match => _match;

    // Matchmaking. The check-in task runs on another thread, so it never
    // touches the game directly: it reads a snapshot the game publishes
    // after each update, and hands reservations over to be picked up there.
    private HashSet<int> _reserved = [];
    private HashSet<int>? _offeredReservations;
    private ServerStatus _status = new(MatchPhase.Waiting, [], 0);

    /// <summary>Who is here, as of the last update. Safe to read from any thread.</summary>
    public ServerStatus Status => Volatile.Read(ref _status);

    /// <summary>
    /// The accounts the matchmaker is holding seats for here. Safe to call from
    /// any thread; takes effect at the next update. Replaces the earlier list.
    /// </summary>
    public void OfferReservations(IEnumerable<int> accountIds) =>
        Interlocked.Exchange(ref _offeredReservations, accountIds.ToHashSet());

    /// <summary>The seats being held right now (game thread).</summary>
    public IReadOnlyCollection<int> Reserved => _reserved;

    /// <summary>How long a matchmaking server waits for the rest of a group before starting anyway (10 s).</summary>
    public const int GroupWaitTicks = GameConstants.TickRate * 10;

    private long? _waitingSinceTick;

    /// <summary>
    /// A group arrives over a second or so. Starting when the first two are in
    /// would drop the rest into a match already under way, so wait for
    /// everyone, but not forever: someone may never come.
    /// </summary>
    private void UpdateStartHold()
    {
        if (_match.Phase != MatchPhase.Waiting || world.Players.Count == 0)
        {
            _waitingSinceTick = null;
            _match.HoldStart = false;
            return;
        }

        _waitingSinceTick ??= world.Tick;
        bool someoneMissing = _reserved.Any(id => !_connections.Values.Any(c => c.AccountId == id && c.PlayerId is not null));
        _match.HoldStart = _rules.MatchmakingOnly && someoneMissing && world.Tick - _waitingSinceTick < GroupWaitTicks;
    }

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

        _match.PlayerLeaving(playerId); // Before removing, so their score is kept.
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
        if (Interlocked.Exchange(ref _offeredReservations, null) is { } offered)
            _reserved = offered;

        if (steps <= 0)
            return;

        for (int i = 0; i < steps; i++)
        {
            UpdateStartHold();
            world.Step();
            if (_match.AfterStep(out var finished))
                OnMatchPhaseChanged(finished);
        }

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

        PublishStatus();
    }

    private void PublishStatus()
    {
        var joined = _connections.Values.Where(c => c.PlayerId is not null).ToList();
        var accounts = joined.Where(c => c.AccountId is not null).Select(c => c.AccountId!.Value).ToArray();
        Volatile.Write(ref _status, new ServerStatus(_match.Phase, accounts, joined.Count - accounts.Length));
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

        // Who is this? A valid token names the account; no token means a guest.
        TokenClaims? account = null;
        if (join.Token.Length > 0 && _rules.TokenKey is byte[] key)
        {
            if (!AccessToken.TryVerify(join.Token, key, _rules.UnixNow(), out var claims))
            {
                Reject(connectionId, RejectReason.BadToken);
                return;
            }
            account = claims;
        }
        else if (_rules.TokenKey is not null && !_rules.AllowGuests)
        {
            Reject(connectionId, RejectReason.LoginRequired);
            return;
        }

        // A matchmaking server takes only the players sent here, plus anyone
        // already playing who reconnects (their old connection is replaced below).
        if (_rules.MatchmakingOnly && (account is not TokenClaims sent ||
            (!_reserved.Contains(sent.AccountId) && !_connections.Values.Any(c => c.AccountId == sent.AccountId))))
        {
            Reject(connectionId, RejectReason.NotReserved);
            return;
        }

        // One place per account. If it's already playing (say the game crashed
        // and the old connection hasn't timed out yet), the new log-in wins.
        if (account is TokenClaims claimed)
        {
            int? oldConnection = _connections
                .Where(c => c.Key != connectionId && c.Value.AccountId == claimed.AccountId)
                .Select(c => (int?)c.Key)
                .FirstOrDefault();

            if (oldConnection is int oldId)
            {
                _log($"account {claimed.AccountId} logged in again; dropping connection {oldId}");
                Kick(oldId, Packets.Encode(new JoinRejected(RejectReason.LoggedInElsewhere)));
            }
        }

        var player = world.AddPlayer();
        if (player is null)
        {
            Reject(connectionId, RejectReason.ServerFull);
            return;
        }

        connection.PlayerId = player.Id;
        connection.AccountId = account?.AccountId;
        connection.Info = account is TokenClaims named
            ? new PlayerInfo(player.Id, named.Username, isGuest: false)
            : new PlayerInfo(player.Id, $"Guest {player.Id}", isGuest: true);

        _log(account is TokenClaims who
            ? $"player {player.Id} joined as {who.Username} (account {who.AccountId}, connection {connectionId})"
            : $"player {player.Id} joined as a guest (connection {connectionId})");
        transport.Send(connectionId, Packets.Encode(new Welcome(player.Id, GameConstants.TickRate)), Delivery.Reliable);

        // The newcomer learns everyone's name, and everyone learns theirs.
        foreach (var (otherId, other) in _connections)
        {
            if (otherId != connectionId && other.Info is PlayerInfo info)
                transport.Send(connectionId, Packets.Encode(info), Delivery.Reliable);
        }
        Broadcast(Packets.Encode(connection.Info), Delivery.Reliable);

        _match.PlayerJoined(player.Id, connection.AccountId, connection.Info.Name);
        transport.Send(connectionId, Packets.Encode(_match.State), Delivery.Reliable);
    }

    private void OnMatchPhaseChanged(MatchResult? finished)
    {
        Broadcast(Packets.Encode(_match.State), Delivery.Reliable);

        if (finished is null)
        {
            if (_match.Phase == MatchPhase.Playing)
                _log($"match started with {world.Players.Count} players");
            return;
        }

        var rows = finished.Ranked
            .Take(MatchResults.MaxRows)
            .Select(p => new ResultRow(p.PlayerId, p.Name, p.Kills, p.Deaths, p.IsGuest, p.LeftEarly))
            .ToList();
        Broadcast(Packets.Encode(new MatchResults(rows, finished.Rated)), Delivery.Reliable);

        string scores = string.Join(", ", finished.Ranked.Select(p => $"{p.Name} {p.Kills}/{p.Deaths}{(p.LeftEarly ? " (left)" : "")}"));
        if (finished.Rated)
        {
            _log($"match over: {scores}");
            reporter?.Report(finished);
        }
        else
        {
            _log($"match ended early, too soon to rate (not reported): {scores}");
        }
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

    private void Kick(int connectionId, byte[]? farewell = null)
    {
        // Remove the player now. If the transport reports this disconnect
        // back later, OnDisconnected finds no connection and does nothing.
        OnDisconnected(connectionId);
        _connections.Remove(connectionId);
        transport.Disconnect(connectionId, farewell);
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

/// <summary>What the matchmaker is told about a server: its match phase and who is on it.</summary>
public sealed record ServerStatus(MatchPhase Phase, IReadOnlyList<int> AccountIds, int GuestCount);
