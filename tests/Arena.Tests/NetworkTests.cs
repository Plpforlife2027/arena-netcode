using System.Diagnostics;
using Arena.Server;
using Arena.Shared;
using Arena.Shared.Protocol;
using LiteNetLib;

namespace Arena.Tests;

/// <summary>A bare-bones client over real UDP, standing in for Unity until part 5.</summary>
internal sealed class TestClient : IDisposable
{
    private readonly NetManager _manager;

    public List<IMessage> Received { get; } = [];
    public NetPeer? Peer { get; private set; }
    public bool Disconnected { get; private set; }
    public IMessage? Farewell { get; private set; }

    public TestClient(int port, string key = LiteNetTransport.ConnectionKey)
    {
        var listener = new EventBasedNetListener();
        _manager = new NetManager(listener) { AutoRecycle = true };

        listener.PeerConnectedEvent += peer => Peer = peer;
        listener.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            if (Packets.TryDecode(reader.GetRemainingBytesSpan(), out var message))
                Received.Add(message!);
        };
        listener.PeerDisconnectedEvent += (_, info) =>
        {
            Disconnected = true;
            if (info.AdditionalData.AvailableBytes > 0 &&
                Packets.TryDecode(info.AdditionalData.GetRemainingBytesSpan(), out var farewell))
                Farewell = farewell;
        };

        _manager.Start();
        _manager.Connect("127.0.0.1", port, key);
    }

    public void Poll() => _manager.PollEvents();

    public void Send(IMessage message, DeliveryMethod delivery = DeliveryMethod.ReliableOrdered) =>
        Peer!.Send(Packets.Encode(message), delivery);

    public void SendRaw(byte[] bytes) => Peer!.Send(bytes, DeliveryMethod.ReliableOrdered);

    public void Leave() => _manager.DisconnectAll();

    /// <summary>Vanishes without telling the server, like a crash or a pulled cable.</summary>
    public void Crash() => _manager.Stop(sendDisconnectMessages: false);

    public IEnumerable<T> All<T>() => Received.OfType<T>();

    public void Dispose() => _manager.Stop();
}

/// <summary>
/// End-to-end tests over real UDP on this PC: the actual server code and
/// LiteNetLib, nothing faked. Slower than the other tests, but they prove
/// the pieces work together.
/// </summary>
[Collection(RealNetworkCollection.Name)]
public sealed class NetworkTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly LiteNetTransport _transport = new();
    private readonly GameServer _server;
    private readonly List<TestClient> _clients = [];

    public NetworkTests()
    {
        _server = new GameServer(new World(), _transport);
        _transport.Attach(_server);
        _transport.Start(0); // Port 0: let the OS pick a free one so tests never clash.
    }

    private TestClient Connect(string key = LiteNetTransport.ConnectionKey)
    {
        var client = new TestClient(_transport.Port, key);
        _clients.Add(client);
        return client;
    }

    /// <summary>Runs server and clients together until the condition holds or time runs out.</summary>
    private void RunUntil(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < (timeout ?? Timeout))
        {
            _transport.Poll();
            _server.Update(1);
            foreach (var client in _clients)
                client.Poll();

            if (condition())
                return;

            Thread.Sleep(5);
        }

        Assert.Fail($"Timed out waiting for: {what}");
    }

    private TestClient ConnectAndJoin()
    {
        var client = Connect();
        RunUntil(() => client.Peer is not null, "connection");
        client.Send(new JoinRequest(Packets.ProtocolVersion));
        RunUntil(() => client.All<Welcome>().Any(), "welcome");
        return client;
    }

    [Fact]
    public void TwoClients_JoinAndSeeEachOther()
    {
        var a = ConnectAndJoin();
        var b = ConnectAndJoin();

        int idA = a.All<Welcome>().Single().PlayerId;
        int idB = b.All<Welcome>().Single().PlayerId;
        Assert.NotEqual(idA, idB);

        RunUntil(() => b.All<WorldUpdate>().Any(u => u.Players.Count == 2), "B sees two players");
        RunUntil(() => a.All<WorldUpdate>().Any(u => u.Players.Count == 2), "A sees two players");
    }

    [Fact]
    public void OneClientsInput_MovesThemOnTheOtherClientsScreen()
    {
        var a = ConnectAndJoin();
        var b = ConnectAndJoin();
        int idA = a.All<Welcome>().Single().PlayerId;

        RunUntil(() => b.All<WorldUpdate>().Any(u => u.Players.Any(p => p.Id == idA)), "B sees A");
        float startX = b.All<WorldUpdate>().Last().Players.Single(p => p.Id == idA).Position.X;

        uint sequence = 0;
        RunUntil(() =>
        {
            // Like a real client: send the held keys every loop, without guaranteed delivery.
            a.Send(new InputMessage(++sequence, InputFlags.Right), DeliveryMethod.Unreliable);
            var latest = b.All<WorldUpdate>().LastOrDefault()?.Players.SingleOrDefault(p => p.Id == idA);
            return latest is { } state && state.Position.X > startX + 1f;
        }, "A moves right by at least 1 unit, as seen by B");
    }

    [Fact]
    public void Leaving_IsSeenByTheOtherClient()
    {
        var a = ConnectAndJoin();
        var b = ConnectAndJoin();
        int idA = a.All<Welcome>().Single().PlayerId;

        a.Leave();

        RunUntil(() => b.All<PlayerLeft>().Any(l => l.PlayerId == idA), "B told that A left");
        Assert.DoesNotContain(_server.World.Players, p => p.Id == idA);
    }

    [Fact]
    public void CrashedClient_IsRemovedAfterTheTimeout_AndOthersAreTold()
    {
        var a = ConnectAndJoin();
        var b = ConnectAndJoin();
        int idA = a.All<Welcome>().Single().PlayerId;

        var crashedAt = Stopwatch.StartNew();
        a.Crash(); // No goodbye: the server only notices when packets stop.

        RunUntil(() => b.All<PlayerLeft>().Any(l => l.PlayerId == idA), "B told that A left", TimeSpan.FromSeconds(10));

        // LiteNetTransport gives up after 5 seconds of silence.
        Assert.InRange(crashedAt.Elapsed.TotalSeconds, 4.5, 7);
        Assert.DoesNotContain(_server.World.Players, p => p.Id == idA);
    }

    [Fact]
    public void WrongVersion_ClientIsToldWhy()
    {
        var client = Connect();
        RunUntil(() => client.Peer is not null, "connection");
        client.Send(new JoinRequest(Packets.ProtocolVersion + 1));

        RunUntil(() => client.Disconnected, "disconnect");
        Assert.Equal(RejectReason.WrongVersion, Assert.IsType<JoinRejected>(client.Farewell).Reason);
    }

    [Fact]
    public void WrongConnectionKey_IsRefused()
    {
        var client = Connect("not-the-key");
        RunUntil(() => client.Disconnected, "refusal");
        Assert.Equal(0, _server.ConnectionCount);
    }

    [Fact]
    public void GarbageOverTheNetwork_KicksTheSender_AndTheServerKeepsRunning()
    {
        var good = ConnectAndJoin();
        var bad = ConnectAndJoin();

        var random = new Random(7);
        for (int i = 0; i < GameServer.MaxBadPackets; i++)
        {
            var junk = new byte[random.Next(1, 40)];
            random.NextBytes(junk);
            junk[0] = 0xEE; // Never a valid type, so each one counts as bad.
            bad.SendRaw(junk);
        }

        RunUntil(() => bad.Disconnected, "bad client kicked");

        int before = good.All<WorldUpdate>().Count();
        RunUntil(() => good.All<WorldUpdate>().Count() > before + 5, "good client still getting updates");
        Assert.Single(_server.World.Players);
    }

    public void Dispose()
    {
        foreach (var client in _clients)
            client.Dispose();
        _transport.Dispose();
    }
}
