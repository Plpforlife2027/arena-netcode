using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Arena.Client;
using Arena.Server;
using Arena.Shared;

namespace Arena.Tests;

/// <summary>
/// The load test found that about 1 join in 250 to 600 failed on a busy machine.
/// LiteNetLib tells a player they're accepted just before it adds them to its
/// list, so if the server pauses right there, the player's first packets get
/// the answer "I don't know you". These tests make that happen every time.
/// </summary>
[Collection(RealNetworkCollection.Name)]
public sealed class InterruptedJoinTests : IDisposable
{
    private readonly LiteNetTransport _transport = new();
    private readonly GameServer _server;
    private readonly ArenaClient _client = new();

    public InterruptedJoinTests()
    {
        _server = new GameServer(new World(), _transport);
        _transport.Attach(_server);
        _transport.Start(0);
    }

    /// <summary>Passes packets on both ways, but follows the first few "accepted" answers with "I don't know you".</summary>
    private sealed class ForgetfulRelay : IDisposable
    {
        private const byte ConnectAccept = 7, PeerNotFound = 15, PropertyBits = 0x1F; // LiteNetLib's packet types.
        private readonly UdpClient _front = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly UdpClient _back = new(new IPEndPoint(IPAddress.Loopback, 0));
        private int _toForget;

        public ForgetfulRelay(int serverPort, int forgetTimes)
        {
            _toForget = forgetTimes;
            _back.Connect(IPAddress.Loopback, serverPort);
            _ = Relay();

            async Task Relay()
            {
                try
                {
                    var first = await _front.ReceiveAsync();
                    await _back.SendAsync(first.Buffer);
                    await Task.WhenAll(ToServer(), ToClient(first.RemoteEndPoint));
                }
                catch (Exception e) when (e is ObjectDisposedException or SocketException) { } // The test is over.
            }

            async Task ToServer()
            {
                while (true) await _back.SendAsync((await _front.ReceiveAsync()).Buffer);
            }

            async Task ToClient(IPEndPoint client)
            {
                while (true)
                {
                    byte[] packet = (await _back.ReceiveAsync()).Buffer;
                    await _front.SendAsync(packet, client);
                    if ((packet[0] & PropertyBits) == ConnectAccept && _toForget > 0)
                    {
                        _toForget--;
                        await _front.SendAsync(new byte[] { PeerNotFound, 1 }, client);
                    }
                }
            }
        }

        public int Port => ((IPEndPoint)_front.Client.LocalEndPoint!).Port;

        public void Dispose() { _front.Dispose(); _back.Dispose(); }
    }

    private void RunUntil(Func<bool> condition, string what)
    {
        var ticker = new FixedTicker(GameConstants.TickDelta);
        var clock = Stopwatch.StartNew();
        var last = clock.Elapsed;
        while (clock.Elapsed < TimeSpan.FromSeconds(8))
        {
            var now = clock.Elapsed;
            float dt = (float)(now - last).TotalSeconds;
            last = now;
            _transport.Poll();
            _server.Update(ticker.Advance(dt));
            _client.Update(dt, InputFlags.None);
            if (condition())
                return;
            Thread.Sleep(5);
        }
        Assert.Fail($"Timed out waiting for: {what} (status {_client.Status}, {_client.DisconnectReason})");
    }

    [Fact]
    public void ForgottenWhileJoining_TriesAgain_AndGetsIn()
    {
        using var relay = new ForgetfulRelay(_transport.Port, forgetTimes: 1);
        _client.Connect("127.0.0.1", relay.Port);

        RunUntil(() => _client.Status is ClientStatus.Joined or ClientStatus.Disconnected, "an answer");
        Assert.Equal(ClientStatus.Joined, _client.Status);

        RunUntil(() => _client.Players.ContainsKey(_client.LocalPlayerId!.Value), "our own position");
        Assert.Single(_server.World.Players); // The first try left nobody behind.
    }

    [Fact]
    public void ForgottenEveryTime_GivesUp()
    {
        using var relay = new ForgetfulRelay(_transport.Port, forgetTimes: int.MaxValue);
        _client.Connect("127.0.0.1", relay.Port);

        RunUntil(() => _client.Status == ClientStatus.Disconnected, "giving up");
        Assert.NotNull(_client.DisconnectReason);
    }

    public void Dispose()
    {
        _client.Dispose();
        _transport.Dispose();
    }
}
