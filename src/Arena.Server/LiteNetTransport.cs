using System.Net;
using LiteNetLib;

namespace Arena.Server;

/// <summary>
/// The real network, using LiteNetLib over UDP. This is the only file that
/// knows about LiteNetLib; it just passes events to <see cref="GameServer"/>.
/// Not thread-safe: call <see cref="Poll"/> from the game loop's thread.
/// </summary>
public sealed class LiteNetTransport : ITransport, IDisposable
{
    /// <summary>Clients must send this key to connect, which filters out stray traffic.</summary>
    public const string ConnectionKey = "arena-netcode";

    /// <summary>Connections allowed at once, including ones that haven't joined yet.</summary>
    public const int MaxConnections = 16;

    private readonly NetManager _manager;
    private readonly Dictionary<int, NetPeer> _peers = new();
    private GameServer? _server;

    public LiteNetTransport()
    {
        var listener = new EventBasedNetListener();
        _manager = new NetManager(listener)
        {
            AutoRecycle = true,
            DisconnectTimeout = 5000,
        };

        listener.ConnectionRequestEvent += request =>
        {
            if (_peers.Count >= MaxConnections)
                request.Reject();
            else
                request.AcceptIfKey(ConnectionKey);
        };

        listener.PeerConnectedEvent += peer =>
        {
            _peers[peer.Id] = peer;
            _server?.OnConnected(peer.Id);
        };

        listener.PeerDisconnectedEvent += (peer, _) =>
        {
            // LiteNetLib reuses ids. If we already dropped this peer and a new
            // one got its id, this late event must not remove the new one.
            if (!IsCurrent(peer))
                return;

            _peers.Remove(peer.Id);
            _server?.OnDisconnected(peer.Id);
        };

        listener.NetworkReceiveEvent += (peer, reader, _, _) =>
        {
            // Oversized packets are dropped here without being copied.
            if (IsCurrent(peer) && reader.AvailableBytes <= Arena.Shared.Protocol.Packets.MaxPacketSize)
                _server?.OnReceive(peer.Id, reader.GetRemainingBytesSpan());
        };
    }

    /// <summary>The UDP port actually in use (useful when started on port 0).</summary>
    public int Port => _manager.LocalPort;

    public void Attach(GameServer server) => _server = server;

    /// <summary>
    /// Starts listening. By default only this computer can connect, which is
    /// all step 1 needs and avoids opening the PC to the network.
    /// </summary>
    public void Start(int port, bool allowRemote = false)
    {
        bool started = allowRemote
            ? _manager.Start(port)
            : _manager.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, port);

        if (!started)
            throw new InvalidOperationException($"Could not listen on UDP port {port}. Is another server running?");
    }

    /// <summary>Handles everything that arrived since the last call.</summary>
    public void Poll() => _manager.PollEvents();

    public void Send(int connectionId, byte[] data, Delivery delivery)
    {
        if (!_peers.TryGetValue(connectionId, out var peer))
            return;

        peer.Send(data, delivery == Delivery.Reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Sequenced);
    }

    public void Disconnect(int connectionId, byte[]? farewell = null)
    {
        if (!_peers.Remove(connectionId, out var peer))
            return;

        if (farewell is null)
            _manager.DisconnectPeer(peer);
        else
            _manager.DisconnectPeer(peer, farewell);
    }

    public void Dispose() => _manager.Stop();

    private bool IsCurrent(NetPeer peer) =>
        _peers.TryGetValue(peer.Id, out var known) && ReferenceEquals(known, peer);
}
