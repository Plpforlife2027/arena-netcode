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

        /// <summary>Times to try getting in when the server forgets us halfway.</summary>
        private const int MaxConnectAttempts = 3;

        private readonly NetManager _manager;
        private string _host = string.Empty;
        private int _port;
        private int _connectAttempts;
        private readonly Dictionary<int, Vector2> _players = new Dictionary<int, Vector2>();
        private readonly Dictionary<int, Vector2> _smoothed = new Dictionary<int, Vector2>();
        private readonly Dictionary<int, int> _health = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _drawnHealth = new Dictionary<int, int>();
        private readonly List<(uint Tick, Dictionary<int, int> Health)> _healthHistory = new List<(uint, Dictionary<int, int>)>();
        private readonly Dictionary<int, int> _kills = new Dictionary<int, int>();
        private readonly Dictionary<int, PlayerInfo> _names = new Dictionary<int, PlayerInfo>();
        private string _token = string.Empty;
        private readonly Predictor _predictor = new Predictor();
        private readonly PlayerInput[] _recentInputs = new PlayerInput[InputMessage.MaxInputs];
        private readonly List<Shot> _shotsToShow = new List<Shot>();
        private Interpolator _interpolator = new Interpolator();
        private NetPeer? _server;
        private uint _inputSequence;
        private uint _lastShotSequence;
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

        /// <summary>
        /// A shot to draw. Our own appear the moment we fire (predicted); other
        /// players' appear when our delayed view of the game reaches the moment
        /// they fired, so they line up with where we see the shooter.
        /// </summary>
        public event Action<ShotView>? ShotFired;

        /// <summary>The server confirmed one of our shots hit this player.</summary>
        public event Action<int>? HitConfirmed;

        /// <summary>Every player's health (0 = dead, waiting to respawn), from the newest update.</summary>
        public IReadOnlyDictionary<int, int> Health => _health;

        /// <summary>Waiting for players, playing, or showing results.</summary>
        public MatchPhase MatchPhase { get; private set; } = MatchPhase.Waiting;

        /// <summary>Server tick the current phase ends on (0 while waiting).</summary>
        public uint PhaseEndsAtTick { get; private set; }

        /// <summary>Seconds until the phase ends, counted with the server's ticks; 0 while waiting.</summary>
        public float PhaseSecondsLeft => PhaseEndsAtTick == 0 || LatestTick >= PhaseEndsAtTick
            ? 0f
            : (PhaseEndsAtTick - LatestTick) / (float)GameConstants.TickRate;

        /// <summary>The final scores of the last match, best first; null until one ends.</summary>
        public MatchResults? LastResults { get; private set; }

        /// <summary>Raised when a match ends, with its results.</summary>
        public event Action<MatchResults>? MatchEnded;

        /// <summary>Every player's name and whether they are a guest, sent once when they join.</summary>
        public IReadOnlyDictionary<int, PlayerInfo> Names => _names;

        /// <summary>The name to show for a player: their username, "Guest 3", or "Player 3" if not known yet.</summary>
        public string NameOf(int playerId) => _names.TryGetValue(playerId, out var info) ? info.Name : $"Player {playerId}";

        /// <summary>Every player's kill count, from the newest update.</summary>
        public IReadOnlyDictionary<int, int> Kills => _kills;

        /// <summary>
        /// Health as of the moment being drawn: other players are drawn about
        /// 100 ms in the past, so their deaths must show then too, not early.
        /// Our own is current. Use this for drawing.
        /// </summary>
        public IReadOnlyDictionary<int, int> DrawnHealth => _drawnHealth;

        /// <summary>Our own health, or 0 before joining.</summary>
        public int LocalHealth => LocalPlayerId is int me && _health.TryGetValue(me, out int h) ? h : 0;

        /// <summary>Shots we fired, and how many the server said hit.</summary>
        public long ShotsFired { get; private set; }
        public long HitsConfirmed { get; private set; }

        /// <param name="token">From logging in to the web service; empty to join as a guest.</param>
        public void Connect(string host, int port, string token = "")
        {
            if (Status != ClientStatus.NotStarted)
                throw new InvalidOperationException("Already started; make a new client to reconnect.");

            if (!_manager.Start())
                throw new InvalidOperationException("Could not open a UDP socket.");

            _token = token ?? string.Empty;
            Status = ClientStatus.Connecting;
            _host = host;
            _port = port;
            ConnectToServer();
        }

        private void ConnectToServer()
        {
            _connectAttempts++;
            _manager.Connect(_host, _port, ConnectionKey);
        }

        /// <summary>Handles network events and sends the held keys at the server's tick rate.</summary>
        public void Update(float deltaSeconds, InputFlags input) => Update(deltaSeconds, input, Vector2.UnitX);

        /// <summary>
        /// Handles network events and sends the held keys at the server's tick
        /// rate. <paramref name="aim"/> is the direction to shoot in when
        /// <see cref="InputFlags.Fire"/> is held.
        /// </summary>
        public void Update(float deltaSeconds, InputFlags input, Vector2 aim)
        {
            _manager.PollEvents();

            _interpolator.Advance(deltaSeconds);
            _interpolator.Sample(_smoothed);
            SampleDrawnHealth();
            ReleaseShotsReachedByOurView();

            if (Status == ClientStatus.Joined && _server != null)
            {
                _sinceLastSend += Math.Max(0f, deltaSeconds);
                if (_sinceLastSend >= _sendInterval)
                {
                    // Don't send a burst after a hitch; one tick of input is enough.
                    _sinceLastSend %= _sendInterval;
                    SendInput(_server, input, aim);
                }
            }

            _predictor.Advance(deltaSeconds);
            if (PredictionEnabled && LocalPlayerId is int me && _predictor.HasPosition)
                _smoothed[me] = _predictor.DrawPosition(_sinceLastSend / _sendInterval);
        }

        private void SendInput(NetPeer server, InputFlags keys, Vector2 aim)
        {
            uint sequence = ++_inputSequence;

            // A shot records the moment we're looking at, so the server can
            // check it against what we saw (lag compensation).
            var input = (keys & InputFlags.Fire) != 0
                ? PlayerInput.Firing(keys, aim, _interpolator.RenderTick)
                : new PlayerInput(keys);

            // Our shot leaves from where we stand before this tick's move, as on the server.
            Vector2 origin = _predictor.HasPosition ? _predictor.Position
                : LocalPlayerId is int me && _players.TryGetValue(me, out var p) ? p : Vector2.Zero;

            // Move ourselves now instead of waiting for the server's answer.
            _predictor.ApplyInput(sequence, keys);

            // Between matches the server ignores shots, so don't draw any.
            if (input.Fire && LocalHealth > 0 && MatchPhase != MatchPhase.Over &&
                (_lastShotSequence == 0 || sequence >= _lastShotSequence + Combat.FireCooldownTicks))
            {
                _lastShotSequence = sequence;
                ShotsFired++;
                ShotFired?.Invoke(PredictShot(origin, input.AimDirection));
            }

            // Newest first, followed by the last few again. Sent unreliably:
            // if this packet is lost, the next one 33 ms later carries the same
            // inputs, which is quicker than waiting for a resend.
            Array.Copy(_recentInputs, 0, _recentInputs, 1, _recentInputs.Length - 1);
            _recentInputs[0] = input;
            int count = (int)Math.Min(sequence, (uint)_recentInputs.Length);
            var message = new InputMessage(sequence, new ArraySegment<PlayerInput>(_recentInputs, 0, count));
            server.Send(Packets.Encode(message), DeliveryMethod.Unreliable);
        }

        /// <summary>Our own shot, checked against the players as we see them, to draw it at once.</summary>
        private ShotView PredictShot(Vector2 origin, Vector2 direction)
        {
            int me = LocalPlayerId ?? 0;
            int hit = 0;
            float nearest = Combat.ShotRange;
            foreach (var pair in _smoothed)
            {
                if (pair.Key == me || !_drawnHealth.TryGetValue(pair.Key, out int health) || health <= 0)
                    continue;

                if (Combat.HitDistance(origin, direction, pair.Value, GameConstants.PlayerRadius) is float distance && distance < nearest)
                {
                    nearest = distance;
                    hit = pair.Key;
                }
            }

            return new ShotView(me, origin, origin + direction * nearest, hit, isOwn: true);
        }

        /// <summary>Picks the health values from the newest update at or before the moment being drawn.</summary>
        private void SampleDrawnHealth()
        {
            _drawnHealth.Clear();
            if (_healthHistory.Count == 0)
                return;

            int index = 0;
            while (index + 1 < _healthHistory.Count && _healthHistory[index + 1].Tick <= _interpolator.RenderTick)
                index++;
            if (index > 0)
                _healthHistory.RemoveRange(0, index); // Older ones are no longer needed.

            foreach (var pair in _healthHistory[0].Health)
                _drawnHealth[pair.Key] = pair.Value;

            if (LocalPlayerId is int me && _health.TryGetValue(me, out int mine))
                _drawnHealth[me] = mine;
        }

        /// <summary>Shows other players' shots once our delayed view reaches the tick they fired.</summary>
        private void ReleaseShotsReachedByOurView()
        {
            for (int i = 0; i < _shotsToShow.Count; i++)
            {
                var shot = _shotsToShow[i];
                if (shot.Tick > _interpolator.RenderTick)
                    continue;

                _shotsToShow.RemoveAt(i--);
                ShotFired?.Invoke(new ShotView(shot.ShooterId, shot.From, shot.To, shot.HitPlayerId, isOwn: false));
            }
        }

        public void Disconnect() => _manager.DisconnectAll();

        public void Dispose() => _manager.Stop();

        private void OnConnected(NetPeer peer)
        {
            _server = peer;
            Status = ClientStatus.Joining;
            peer.Send(Packets.Encode(new JoinRequest(Packets.ProtocolVersion, _token)), DeliveryMethod.ReliableOrdered);
        }

        private void OnDisconnected(NetPeer peer, DisconnectInfo info)
        {
            _server = null;

            // LiteNetLib accepts us a moment before it adds us to its list. If a
            // busy server pauses right in between, it answers our first packets
            // with "I don't know you". Nothing is wrong, so just try again.
            if (info.Reason == LiteNetLib.DisconnectReason.PeerNotFound && LocalPlayerId == null &&
                _connectAttempts < MaxConnectAttempts)
            {
                Status = ClientStatus.Connecting;
                ConnectToServer();
                return;
            }

            LocalPlayerId = null;

            if (info.AdditionalData.AvailableBytes > 0 &&
                Packets.TryDecode(info.AdditionalData.GetRemainingBytesSpan(), out var farewell) &&
                farewell is JoinRejected rejected)
            {
                RejectReason = rejected.Reason;
                Status = ClientStatus.Rejected;
                DisconnectReason = DescribeRejection(rejected.Reason);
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
            _health.Clear();
            _drawnHealth.Clear();
            _healthHistory.Clear();
            _kills.Clear();
            _names.Clear();
            MatchPhase = MatchPhase.Waiting;
            PhaseEndsAtTick = 0;
            _shotsToShow.Clear();
        }

        /// <summary>What to tell the player when the server turns them away.</summary>
        public static string DescribeRejection(RejectReason reason) => reason switch
        {
            Shared.Protocol.RejectReason.ServerFull => "The server is full.",
            Shared.Protocol.RejectReason.WrongVersion => "This game is a different version from the server.",
            Shared.Protocol.RejectReason.LoginRequired => "This server needs you to log in.",
            Shared.Protocol.RejectReason.BadToken => "Your log-in has expired or isn't valid here. Please log in again.",
            Shared.Protocol.RejectReason.LoggedInElsewhere => "Your account joined the game from somewhere else.",
            Shared.Protocol.RejectReason.NotReserved => "This server is for matchmaking. Use Find match to get a seat.",
            _ => $"The server refused to let us in ({reason}).",
        };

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
                    _health.Remove(left.PlayerId);
                    _kills.Remove(left.PlayerId);
                    _names.Remove(left.PlayerId);
                    break;

                case MatchState state:
                    MatchPhase = state.Phase;
                    PhaseEndsAtTick = state.PhaseEndsAtTick;
                    break;

                case MatchResults results:
                    LastResults = results;
                    MatchEnded?.Invoke(results);
                    break;

                case PlayerInfo info:
                    _names[info.PlayerId] = info;
                    break;

                case Shot shot when shot.ShooterId == LocalPlayerId:
                    // Already drawn when we fired; just count the hit.
                    if (shot.HitPlayerId != 0)
                    {
                        HitsConfirmed++;
                        HitConfirmed?.Invoke(shot.HitPlayerId);
                    }
                    break;

                case Shot shot:
                    if (_shotsToShow.Count < 64)
                        _shotsToShow.Add(shot);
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
                _health[player.Id] = player.Health;
                _kills[player.Id] = player.Kills;
                present.Add(player.Id);

                if (player.Id == LocalPlayerId)
                {
                    // While dead the server ignores our movement, so the prediction
                    // must too. Dying and respawning move us in ways we couldn't
                    // predict, so those aren't counted as prediction errors.
                    bool aliveChanged = _predictor.Frozen == player.IsAlive;
                    _predictor.Frozen = !player.IsAlive;
                    _predictor.Reconcile(player.Position, player.LastInputSequence, expectedJump: aliveChanged);
                }
            }

            // Anyone missing from the update has gone, even if PlayerLeft was delayed.
            foreach (int id in new List<int>(_players.Keys))
            {
                if (!present.Contains(id) && _players.Remove(id))
                {
                    _health.Remove(id);
                    _kills.Remove(id);
                    PlayerRemoved?.Invoke(id);
                }
            }

            // Remember health per tick, to draw it in step with the delayed positions.
            _healthHistory.Add((update.Tick, new Dictionary<int, int>(_health)));
            if (_healthHistory.Count > 64)
                _healthHistory.RemoveAt(0);

            WorldUpdated?.Invoke();
        }
    }
}
