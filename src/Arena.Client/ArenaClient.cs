using System;
using System.Collections.Generic;
using System.Numerics;
using Arena.Shared;
using Arena.Shared.Protocol;
using LiteNetLib;

namespace Arena.Client
{
    public enum ClientStatus
    {
        NotStarted,
        Connecting,
        Joining,
        Joined,
        Rejected,
        Disconnected,
    }

    /// <summary>
    /// Talks to the arena server. Call <see cref="Update"/> once per frame
    /// with the keys held; read <see cref="Players"/> to know what to draw.
    /// Single-threaded: use it from Unity's main thread only.
    /// </summary>
    public sealed class ArenaClient : IDisposable
    {
        /// <summary>Must match the server's key, or the connection is refused.</summary>
        public const string ConnectionKey = "arena-netcode";

        private readonly NetManager _manager;
        private readonly Dictionary<int, Vector2> _players = new Dictionary<int, Vector2>();
        private readonly Dictionary<int, Vector2> _smoothed = new Dictionary<int, Vector2>();
        private readonly Predictor _predictor = new Predictor();
        private readonly InputFlags[] _recentInputs = new InputFlags[InputMessage.MaxInputs];
        private Interpolator _interpolator = new Interpolator();
        private NetPeer? _server;
        private uint _inputSequence;
        private float _sendInterval = GameConstants.TickDelta;
        private float _sinceLastSend;

        public ArenaClient()
        {
            var listener = new EventBasedNetListener();
            _manager = new NetManager(listener)
            {
                AutoRecycle = true,
                DisconnectTimeout = 5000,
            };

            listener.PeerConnectedEvent += OnConnected;
            listener.PeerDisconnectedEvent += OnDisconnected;
            listener.NetworkReceiveEvent += (peer, reader, channel, delivery) =>
            {
                if (Packets.TryDecode(reader.GetRemainingBytesSpan(), out var message))
                    Handle(message!);
            };
        }

        public ClientStatus Status { get; private set; } = ClientStatus.NotStarted;

        /// <summary>Which player is us, once joined.</summary>
        public int? LocalPlayerId { get; private set; }

        /// <summary>Why the server refused us, if it did.</summary>
        public RejectReason? RejectReason { get; private set; }

        /// <summary>A human-readable reason for the last disconnect.</summary>
        public string? DisconnectReason { get; private set; }

        /// <summary>Server tick of the newest world update applied.</summary>
        public uint LatestTick { get; private set; }

        /// <summary>Every player's position from the newest world update, by player id. Jumps 30 times a second.</summary>
        public IReadOnlyDictionary<int, Vector2> Players => _players;

        /// <summary>
        /// Where to draw every player. Other players are blended between updates,
        /// about 100 ms in the past. Our own player is predicted, so it moves the
        /// moment a key is pressed (unless <see cref="PredictionEnabled"/> is off).
        /// Refreshed by <see cref="Update"/>.
        /// </summary>
        public IReadOnlyDictionary<int, Vector2> SmoothedPlayers => _smoothed;

        /// <summary>The smoothing buffer, for showing debug stats.</summary>
        public Interpolator Interpolation => _interpolator;

        /// <summary>Our own player's prediction, for showing debug stats.</summary>
        public Predictor Prediction => _predictor;

        /// <summary>
        /// Draw our own player where we predict it is (on), or where the server
        /// last said, smoothed like everyone else (off, a round trip behind).
        /// Prediction keeps running either way so the two can be compared.
        /// </summary>
        public bool PredictionEnabled { get; set; } = true;

        /// <summary>
        /// Round-trip time to the server in milliseconds, as measured by LiteNetLib.
        /// (LiteNetLib's own "Ping" is one-way, half of this; games usually show the round trip.)
        /// </summary>
        public int PingMs => _server?.RoundTripTime ?? 0;

        /// <summary>Raised when a player leaves, so the view can remove them.</summary>
        public event Action<int>? PlayerRemoved;

        /// <summary>Raised after each new world update is applied.</summary>
        public event Action? WorldUpdated;

        public void Connect(string host, int port)
        {
            if (Status != ClientStatus.NotStarted)
                throw new InvalidOperationException("Already started; make a new client to reconnect.");

            if (!_manager.Start())
                throw new InvalidOperationException("Could not open a UDP socket.");

            Status = ClientStatus.Connecting;
            _manager.Connect(host, port, ConnectionKey);
        }

        /// <summary>Handles network events and sends the held keys at the server's tick rate.</summary>
        public void Update(float deltaSeconds, InputFlags input)
        {
            _manager.PollEvents();

            _interpolator.Advance(deltaSeconds);
            _interpolator.Sample(_smoothed);

            if (Status == ClientStatus.Joined && _server != null)
            {
                _sinceLastSend += Math.Max(0f, deltaSeconds);
                if (_sinceLastSend >= _sendInterval)
                {
                    // Don't send a burst after a hitch; one tick of input is enough.
                    _sinceLastSend %= _sendInterval;
                    SendInput(_server, input);
                }
            }

            _predictor.Advance(deltaSeconds);
            if (PredictionEnabled && LocalPlayerId is int me && _predictor.HasPosition)
                _smoothed[me] = _predictor.DrawPosition(_sinceLastSend / _sendInterval);
        }

        private void SendInput(NetPeer server, InputFlags input)
        {
            uint sequence = ++_inputSequence;

            // Move ourselves now instead of waiting for the server's answer.
            _predictor.ApplyInput(sequence, input);

            // Newest first, followed by the last few again. Sent unreliably:
            // if this packet is lost, the next one 33 ms later carries the same
            // inputs, which is quicker than waiting for a resend.
            Array.Copy(_recentInputs, 0, _recentInputs, 1, _recentInputs.Length - 1);
            _recentInputs[0] = input;
            int count = (int)Math.Min(sequence, (uint)_recentInputs.Length);
            var message = new InputMessage(sequence, new ArraySegment<InputFlags>(_recentInputs, 0, count));
            server.Send(Packets.Encode(message), DeliveryMethod.Unreliable);
        }

        public void Disconnect() => _manager.DisconnectAll();

        public void Dispose() => _manager.Stop();

        private void OnConnected(NetPeer peer)
        {
            _server = peer;
            Status = ClientStatus.Joining;
            peer.Send(Packets.Encode(new JoinRequest(Packets.ProtocolVersion)), DeliveryMethod.ReliableOrdered);
        }

        private void OnDisconnected(NetPeer peer, DisconnectInfo info)
        {
            _server = null;
            LocalPlayerId = null;

            if (info.AdditionalData.AvailableBytes > 0 &&
                Packets.TryDecode(info.AdditionalData.GetRemainingBytesSpan(), out var farewell) &&
                farewell is JoinRejected rejected)
            {
                RejectReason = rejected.Reason;
                Status = ClientStatus.Rejected;
                DisconnectReason = rejected.Reason == Shared.Protocol.RejectReason.ServerFull
                    ? "The server is full."
                    : "This game is a different version from the server.";
            }
            else
            {
                Status = ClientStatus.Disconnected;
                DisconnectReason = info.Reason switch
                {
                    LiteNetLib.DisconnectReason.ConnectionFailed => "Couldn't reach the server. Is it running?",
                    LiteNetLib.DisconnectReason.Timeout => "Lost connection to the server.",
                    LiteNetLib.DisconnectReason.RemoteConnectionClose => "The server closed the connection.",
                    LiteNetLib.DisconnectReason.DisconnectPeerCalled => "Disconnected.",
                    _ => $"Disconnected ({info.Reason}).",
                };
            }

            foreach (int id in new List<int>(_players.Keys))
                PlayerRemoved?.Invoke(id);
            _players.Clear();
            _interpolator.Clear();
            _smoothed.Clear();
            _predictor.Clear();
        }

        private void Handle(IMessage message)
        {
            switch (message)
            {
                case Welcome welcome:
                    LocalPlayerId = welcome.PlayerId;
                    _sendInterval = 1f / welcome.TickRate;
                    if (welcome.TickRate != _interpolator.TickRate)
                        _interpolator = new Interpolator(tickRate: welcome.TickRate);
                    Status = ClientStatus.Joined;
                    break;

                case WorldUpdate update:
                    ApplyWorldUpdate(update);
                    break;

                case PlayerLeft left:
                    if (_players.Remove(left.PlayerId))
                        PlayerRemoved?.Invoke(left.PlayerId);
                    break;
            }
        }

        private void ApplyWorldUpdate(WorldUpdate update)
        {
            // Updates are sent "latest only", but double-check: never go back in time.
            if (LatestTick != 0 && update.Tick <= LatestTick)
                return;

            LatestTick = update.Tick;
            _interpolator.Add(update.Tick, update.Players);

            var present = new HashSet<int>();
            foreach (var player in update.Players)
            {
                _players[player.Id] = player.Position;
                present.Add(player.Id);

                if (player.Id == LocalPlayerId)
                    _predictor.Reconcile(player.Position, player.LastInputSequence);
            }

            // Anyone missing from the update has gone, even if PlayerLeft was delayed.
            foreach (int id in new List<int>(_players.Keys))
            {
                if (!present.Contains(id) && _players.Remove(id))
                    PlayerRemoved?.Invoke(id);
            }

            WorldUpdated?.Invoke();
        }
    }
}
