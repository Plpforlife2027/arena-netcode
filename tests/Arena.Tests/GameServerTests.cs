using Arena.Server;
using Arena.Shared;
using Arena.Shared.Protocol;

namespace Arena.Tests;

/// <summary>A pretend network that records what the server tried to send.</summary>
internal sealed class FakeTransport : ITransport
{
    public List<(int Connection, IMessage Message, Delivery Delivery)> Sent { get; } = [];
    public List<(int Connection, IMessage? Farewell)> Disconnected { get; } = [];

    public void Send(int connectionId, byte[] data, Delivery delivery)
    {
        Assert.True(Packets.TryDecode(data, out var message), "server sent an undecodable packet");
        Sent.Add((connectionId, message!, delivery));
    }

    public void Disconnect(int connectionId, byte[]? farewell = null)
    {
        IMessage? message = null;
        if (farewell is not null)
            Assert.True(Packets.TryDecode(farewell, out message));
        Disconnected.Add((connectionId, message));
    }

    public IEnumerable<T> SentTo<T>(int connectionId) =>
        Sent.Where(s => s.Connection == connectionId).Select(s => s.Message).OfType<T>();
}

public class GameServerTests
{
    private readonly FakeTransport _net = new();
    private readonly GameServer _server;

    public GameServerTests()
    {
        _server = new GameServer(new World(), _net);
    }

    private void Receive(int connection, IMessage message) =>
        _server.OnReceive(connection, Packets.Encode(message));

    private int Join(int connection)
    {
        _server.OnConnected(connection);
        Receive(connection, new JoinRequest(Packets.ProtocolVersion));
        return _net.SentTo<Welcome>(connection).Single().PlayerId;
    }

    [Fact]
    public void Join_SendsWelcome_Reliably()
    {
        _server.OnConnected(1);
        Receive(1, new JoinRequest(Packets.ProtocolVersion));

        // Welcome first, then the newcomer's own name and the match state.
        Assert.Equal(3, _net.Sent.Count);
        var sent = _net.Sent[0];
        var welcome = Assert.IsType<Welcome>(sent.Message);
        Assert.IsType<PlayerInfo>(_net.Sent[1].Message);
        Assert.IsType<MatchState>(_net.Sent[2].Message);
        Assert.Equal(Delivery.Reliable, sent.Delivery);
        Assert.Equal(GameConstants.TickRate, welcome.TickRate);
        Assert.Single(_server.World.Players);
    }

    [Fact]
    public void JoiningTwice_DoesNotCreateASecondPlayer()
    {
        Join(1);
        Receive(1, new JoinRequest(Packets.ProtocolVersion));

        Assert.Single(_server.World.Players);
        Assert.Single(_net.SentTo<Welcome>(1));
    }

    [Fact]
    public void WrongVersion_IsRejectedAndDisconnected()
    {
        _server.OnConnected(1);
        Receive(1, new JoinRequest(Packets.ProtocolVersion + 1));

        var (connection, farewell) = Assert.Single(_net.Disconnected);
        Assert.Equal(1, connection);
        Assert.Equal(RejectReason.WrongVersion, Assert.IsType<JoinRejected>(farewell).Reason);
        Assert.Empty(_server.World.Players);
    }

    [Fact]
    public void FullServer_RejectsTheNextPlayer()
    {
        for (int c = 1; c <= GameConstants.MaxPlayers; c++)
            Join(c);

        int extra = GameConstants.MaxPlayers + 1;
        _server.OnConnected(extra);
        Receive(extra, new JoinRequest(Packets.ProtocolVersion));

        var (_, farewell) = Assert.Single(_net.Disconnected);
        Assert.Equal(RejectReason.ServerFull, Assert.IsType<JoinRejected>(farewell).Reason);
    }

    [Fact]
    public void Input_MovesThePlayer_OnTheNextTick()
    {
        int id = Join(1);
        var start = _server.World.Players.Single().Position;

        Receive(1, new InputMessage(1, InputFlags.Right));
        _server.Update(1);

        Assert.True(_server.World.Players.Single(p => p.Id == id).Position.X > start.X);
    }

    [Fact]
    public void LateInput_IsIgnored()
    {
        Join(1);
        Receive(1, new InputMessage(5, InputFlags.Right));
        Receive(1, new InputMessage(4, InputFlags.Left)); // Arrived late: older than 5.
        _server.Update(1);

        var player = _server.World.Players.Single();
        Assert.Equal(InputFlags.Right, player.Input);
        Assert.Equal(5u, player.LastInputSequence);
        Assert.Equal(0, player.QueuedInputs);
    }

    [Fact]
    public void ResentInputs_FillTheGapLeftByALostPacket()
    {
        Join(1);
        Receive(1, new InputMessage(1, InputFlags.Right));
        // The packet with input 2 was lost; the next one carries 3, 2 and 1 again.
        Receive(1, new InputMessage(3, [InputFlags.Right, InputFlags.Up, InputFlags.Right]));

        var player = _server.World.Players.Single();
        var applied = new List<(uint, InputFlags)>();
        for (int i = 0; i < 3; i++)
        {
            _server.Update(1);
            applied.Add((player.LastInputSequence, player.Input));
        }

        Assert.Equal([(1u, InputFlags.Right), (2u, InputFlags.Up), (3u, InputFlags.Right)], applied);
    }

    [Fact]
    public void Shots_AreSentReliablyToEveryone_AndHealthAppearsInUpdates()
    {
        int shooter = Join(1);
        int target = Join(2);
        _server.Update(1); // Two players: the match starts, at full health.
        _net.Sent.Clear();

        Receive(1, new InputMessage(1, [PlayerInput.Firing(InputFlags.None, System.Numerics.Vector2.UnitX, 0)]));
        _server.Update(1);

        foreach (int connection in new[] { 1, 2 })
        {
            var shot = Assert.Single(_net.SentTo<Shot>(connection));
            Assert.Equal((shooter, target), (shot.ShooterId, shot.HitPlayerId));
            Assert.Contains(_net.Sent, s => s.Connection == connection && s.Message is Shot && s.Delivery == Delivery.Reliable);
        }

        var update = _net.SentTo<WorldUpdate>(2).Last();
        Assert.Equal(Combat.MaxHealth - Combat.ShotDamage, update.Players.Single(p => p.Id == target).Health);
    }

    [Fact]
    public void InputBeforeJoining_IsIgnored()
    {
        _server.OnConnected(1);
        Receive(1, new InputMessage(1, InputFlags.Up));

        Assert.Empty(_server.World.Players);
        Assert.Empty(_net.Disconnected);
    }

    [Fact]
    public void WorldUpdate_GoesOnlyToJoinedPlayers_AndCanBeDropped()
    {
        Join(1);
        _server.OnConnected(2); // Connected but not joined.
        _net.Sent.Clear();

        _server.Update(1);

        var sent = Assert.Single(_net.Sent);
        Assert.Equal(1, sent.Connection);
        Assert.Equal(Delivery.LatestOnly, sent.Delivery);
        var update = Assert.IsType<WorldUpdate>(sent.Message);
        Assert.Equal(1u, update.Tick);
        Assert.Single(update.Players);
    }

    [Fact]
    public void WorldUpdate_ReportsTheLastInputApplied()
    {
        int id = Join(1);
        Receive(1, new InputMessage(9, InputFlags.Up));
        _server.Update(1);

        var update = _net.SentTo<WorldUpdate>(1).Last();
        Assert.Equal(9u, update.Players.Single(p => p.Id == id).LastInputSequence);
    }

    [Fact]
    public void Leaving_RemovesThePlayer_AndTellsEveryoneElse()
    {
        int leaver = Join(1);
        Join(2);

        _server.OnDisconnected(1);

        Assert.DoesNotContain(_server.World.Players, p => p.Id == leaver);
        var left = Assert.Single(_net.SentTo<PlayerLeft>(2));
        Assert.Equal(leaver, left.PlayerId);
        Assert.Empty(_net.SentTo<PlayerLeft>(1));
    }

    [Fact]
    public void TooManyBadPackets_GetsKicked()
    {
        int id = Join(1);
        Join(2);

        for (int i = 0; i < GameServer.MaxBadPackets; i++)
            _server.OnReceive(1, new byte[] { 0xFF, 0x01 });

        Assert.Contains(_net.Disconnected, d => d.Connection == 1);
        Assert.DoesNotContain(_server.World.Players, p => p.Id == id);
        Assert.Single(_net.SentTo<PlayerLeft>(2));
    }

    [Fact]
    public void AFewBadPackets_AreTolerated()
    {
        Join(1);
        for (int i = 0; i < GameServer.MaxBadPackets - 1; i++)
            _server.OnReceive(1, new byte[] { 0xFF });

        Assert.Empty(_net.Disconnected);
    }

    [Fact]
    public void ClientSendingServerMessages_CountsAsBad()
    {
        Join(1);
        for (int i = 0; i < GameServer.MaxBadPackets; i++)
            Receive(1, new Welcome(1, 30));

        Assert.Contains(_net.Disconnected, d => d.Connection == 1);
    }

    [Fact]
    public void ConnectingButNeverJoining_GetsKickedAfterTimeout()
    {
        _server.OnConnected(1);

        _server.Update(GameServer.JoinTimeoutTicks - 1);
        Assert.Empty(_net.Disconnected);

        _server.Update(1);
        Assert.Contains(_net.Disconnected, d => d.Connection == 1);
    }

    [Fact]
    public void DisconnectAfterKick_IsHarmless()
    {
        Join(1);
        for (int i = 0; i < GameServer.MaxBadPackets; i++)
            _server.OnReceive(1, new byte[] { 0 });

        _server.OnDisconnected(1); // The network may report it again.
        Assert.Equal(0, _server.ConnectionCount);
    }

    [Fact]
    public void UnknownConnection_IsIgnored()
    {
        _server.OnReceive(77, Packets.Encode(new JoinRequest(Packets.ProtocolVersion)));
        _server.OnDisconnected(77);

        Assert.Empty(_server.World.Players);
        Assert.Empty(_net.Sent);
    }
}
