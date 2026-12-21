using System;
using System.Collections.Generic;
using System.Numerics;
using Arena.Shared.Auth;

namespace Arena.Shared.Protocol
{
    /// <summary>The first byte of every packet says which message it is.</summary>
    public enum MessageType : byte
    {
        // Client to server
        JoinRequest = 1,
        Input = 2,

        // Server to client
        Welcome = 10,
        JoinRejected = 11,
        WorldUpdate = 12,
        PlayerLeft = 13,
        Shot = 14,
        PlayerInfo = 15,
        MatchState = 16,
        MatchResults = 17,
    }

    public enum MatchPhase : byte
    {
        /// <summary>Not enough players yet. Players can move and shoot, but nothing counts.</summary>
        Waiting = 0,

        /// <summary>A match is on; it ends at <see cref="MatchState.PhaseEndsAtTick"/>.</summary>
        Playing = 1,

        /// <summary>The match is over; results are shown until the next one starts.</summary>
        Over = 2,
    }

    public enum RejectReason : byte
    {
        ServerFull = 1,
        WrongVersion = 2,

        /// <summary>This server only lets in logged-in players, and no token was sent.</summary>
        LoginRequired = 3,

        /// <summary>The token was expired, damaged, or signed with another key.</summary>
        BadToken = 4,

        /// <summary>Sent to the old connection when the same account joins again from somewhere else.</summary>
        LoggedInElsewhere = 5,

        /// <summary>A matchmaking server only lets in players the matchmaker sent there.</summary>
        NotReserved = 6,
    }

    /// <summary>A message that can be turned into bytes.</summary>
    public interface IMessage
    {
        MessageType Type { get; }
        void WriteBody(PacketWriter writer);
    }

    /// <summary>
    /// Client asks to join. The version stops old clients talking to a newer
    /// server. The token (from logging in to the web service) says who is
    /// joining; empty means a guest.
    /// </summary>
    public sealed class JoinRequest : IMessage
    {
        public JoinRequest(ushort protocolVersion, string token = "")
        {
            if (token.Length > AccessToken.MaxLength)
                throw new ArgumentException("Token is too long.", nameof(token));
            ProtocolVersion = protocolVersion;
            Token = token;
        }

        public ushort ProtocolVersion { get; }
        public string Token { get; }
        public MessageType Type => MessageType.JoinRequest;

        public void WriteBody(PacketWriter writer)
        {
            writer.WriteUInt16(ProtocolVersion);
            writer.WriteAscii(Token, AccessToken.MaxLength);
        }

        internal static bool TryRead(ref PacketReader reader, out JoinRequest? message)
        {
            message = null;
            if (!reader.TryReadUInt16(out ushort version)) return false;

            // Another version may lay out the rest differently (older clients
            // send no token at all). Skip it, so they still get a clear
            // "wrong version" answer instead of being ignored as garbage.
            if (version != Packets.ProtocolVersion)
            {
                reader.SkipRest();
                message = new JoinRequest(version);
                return true;
            }

            if (!reader.TryReadAscii(AccessToken.MaxLength, out string token)) return false;

            message = new JoinRequest(version, token);
            return true;
        }
    }

    /// <summary>
    /// The keys a client held for its newest tick, plus the ticks just before it.
    /// Each input stands for one tick of movement. Sending the last few again
    /// in every packet means a lost packet costs nothing: its inputs arrive in
    /// the next one. Sequence numbers let the server skip ones it already has.
    /// </summary>
    public sealed class InputMessage : IMessage
    {
        /// <summary>Inputs carried per packet: the newest and up to 4 before it.</summary>
        public const int MaxInputs = 5;

        private readonly PlayerInput[] _inputs;

        /// <summary>A single input of keys only.</summary>
        public InputMessage(uint sequence, InputFlags keys)
            : this(sequence, new[] { new PlayerInput(keys) })
        {
        }

        /// <summary>Several inputs of keys only, newest first.</summary>
        public InputMessage(uint sequence, IReadOnlyList<InputFlags> newestFirst)
            : this(sequence, ToInputs(newestFirst))
        {
        }

        /// <param name="sequence">Sequence number of the newest input.</param>
        /// <param name="newestFirst">Inputs for <paramref name="sequence"/>, sequence - 1, and so on.</param>
        public InputMessage(uint sequence, IReadOnlyList<PlayerInput> newestFirst)
        {
            if (newestFirst.Count < 1 || newestFirst.Count > MaxInputs)
                throw new ArgumentOutOfRangeException(nameof(newestFirst), $"Must hold 1 to {MaxInputs} inputs.");
            if (newestFirst.Count > sequence)
                throw new ArgumentOutOfRangeException(nameof(newestFirst), "Sequence numbers start at 1.");

            Sequence = sequence;
            _inputs = new PlayerInput[newestFirst.Count];
            for (int i = 0; i < _inputs.Length; i++)
                _inputs[i] = newestFirst[i];
        }

        /// <summary>Sequence number of the newest input.</summary>
        public uint Sequence { get; }

        /// <summary>Keys held for the newest input.</summary>
        public InputFlags Input => _inputs[0].Keys;

        /// <summary>Inputs newest first: index i belongs to sequence number <c>Sequence - i</c>.</summary>
        public IReadOnlyList<PlayerInput> Inputs => _inputs;

        public MessageType Type => MessageType.Input;

        public void WriteBody(PacketWriter writer)
        {
            writer.WriteUInt32(Sequence);
            writer.WriteByte((byte)_inputs.Length);
            foreach (var input in _inputs)
            {
                writer.WriteByte((byte)input.Keys);

                // Aim and view time only matter for a shot, so only shots pay for them.
                if (input.Fire)
                {
                    writer.WriteUInt16(input.Aim);
                    writer.WriteUInt32(input.ViewTime);
                }
            }
        }

        internal static bool TryRead(ref PacketReader reader, out InputMessage? message)
        {
            message = null;
            if (!reader.TryReadUInt32(out uint sequence)) return false;
            if (!reader.TryReadByte(out byte count) || count < 1 || count > MaxInputs || count > sequence) return false;

            var inputs = new PlayerInput[count];
            for (int i = 0; i < count; i++)
            {
                if (!reader.TryReadByte(out byte keys)) return false;
                ushort aim = 0;
                uint viewTime = 0;
                if ((keys & (byte)InputFlags.Fire) != 0)
                {
                    if (!reader.TryReadUInt16(out aim)) return false;
                    if (!reader.TryReadUInt32(out viewTime)) return false;
                }

                inputs[i] = new PlayerInput((InputFlags)keys, aim, viewTime);
            }

            message = new InputMessage(sequence, inputs);
            return true;
        }

        private static PlayerInput[] ToInputs(IReadOnlyList<InputFlags> keys)
        {
            var inputs = new PlayerInput[keys.Count];
            for (int i = 0; i < inputs.Length; i++)
                inputs[i] = new PlayerInput(keys[i]);
            return inputs;
        }
    }

    /// <summary>Server accepts a join and tells the client which player it is.</summary>
    public sealed class Welcome : IMessage
    {
        public Welcome(int playerId, byte tickRate)
        {
            PlayerId = playerId;
            TickRate = tickRate;
        }

        public int PlayerId { get; }
        public byte TickRate { get; }
        public MessageType Type => MessageType.Welcome;

        public void WriteBody(PacketWriter writer)
        {
            writer.WriteInt32(PlayerId);
            writer.WriteByte(TickRate);
        }

        internal static bool TryRead(ref PacketReader reader, out Welcome? message)
        {
            message = null;
            if (!reader.TryReadInt32(out int id) || id <= 0) return false;
            if (!reader.TryReadByte(out byte rate) || rate == 0) return false;
            message = new Welcome(id, rate);
            return true;
        }
    }

    /// <summary>Server refuses a join. Sent along with the disconnect.</summary>
    public sealed class JoinRejected : IMessage
    {
        public JoinRejected(RejectReason reason) { Reason = reason; }

        public RejectReason Reason { get; }
        public MessageType Type => MessageType.JoinRejected;

        public void WriteBody(PacketWriter writer) => writer.WriteByte((byte)Reason);

        internal static bool TryRead(ref PacketReader reader, out JoinRejected? message)
        {
            message = null;
            if (!reader.TryReadByte(out byte reason)) return false;
            if (!Enum.IsDefined(typeof(RejectReason), reason)) return false;
            message = new JoinRejected((RejectReason)reason);
            return true;
        }
    }

    /// <summary>One player's state inside a world update.</summary>
    public readonly struct PlayerState : IEquatable<PlayerState>
    {
        public PlayerState(int id, Vector2 position, uint lastInputSequence, byte health = Combat.MaxHealth, ushort kills = 0)
        {
            Id = id;
            Position = position;
            LastInputSequence = lastInputSequence;
            Health = health;
            Kills = kills;
        }

        public int Id { get; }
        public Vector2 Position { get; }

        /// <summary>0 means dead and waiting to come back.</summary>
        public byte Health { get; }

        public ushort Kills { get; }

        public bool IsAlive => Health > 0;

        /// <summary>
        /// The newest input the server has applied for this player. The player's own
        /// client uses it to replay the inputs the server hasn't applied yet.
        /// </summary>
        public uint LastInputSequence { get; }

        public bool Equals(PlayerState other) =>
            Id == other.Id && Position == other.Position && LastInputSequence == other.LastInputSequence &&
            Health == other.Health && Kills == other.Kills;

        public override bool Equals(object? obj) => obj is PlayerState other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Id, Position, LastInputSequence, Health, Kills);
    }

    /// <summary>Everyone's position at one server tick. Sent every tick.</summary>
    public sealed class WorldUpdate : IMessage
    {
        public WorldUpdate(uint tick, IReadOnlyList<PlayerState> players)
        {
            Tick = tick;
            Players = players;
        }

        public uint Tick { get; }
        public IReadOnlyList<PlayerState> Players { get; }
        public MessageType Type => MessageType.WorldUpdate;

        public void WriteBody(PacketWriter writer)
        {
            if (Players.Count > byte.MaxValue)
                throw new InvalidOperationException("Too many players for one update.");

            writer.WriteUInt32(Tick);
            writer.WriteByte((byte)Players.Count);
            foreach (var p in Players)
            {
                writer.WriteInt32(p.Id);
                writer.WriteFloat(p.Position.X);
                writer.WriteFloat(p.Position.Y);
                writer.WriteUInt32(p.LastInputSequence);
                writer.WriteByte(p.Health);
                writer.WriteUInt16(p.Kills);
            }
        }

        internal static bool TryRead(ref PacketReader reader, out WorldUpdate? message)
        {
            message = null;
            if (!reader.TryReadUInt32(out uint tick)) return false;
            if (!reader.TryReadByte(out byte count) || count > GameConstants.MaxPlayers) return false;

            var players = new PlayerState[count];
            for (int i = 0; i < count; i++)
            {
                if (!reader.TryReadInt32(out int id) || id <= 0) return false;
                if (!reader.TryReadFiniteFloat(out float x)) return false;
                if (!reader.TryReadFiniteFloat(out float y)) return false;
                if (!reader.TryReadUInt32(out uint lastInput)) return false;
                if (!reader.TryReadByte(out byte health) || health > Combat.MaxHealth) return false;
                if (!reader.TryReadUInt16(out ushort kills)) return false;
                players[i] = new PlayerState(id, new Vector2(x, y), lastInput, health, kills);
            }

            message = new WorldUpdate(tick, players);
            return true;
        }
    }

    /// <summary>
    /// Someone fired. Sent reliably to everyone so they can draw the shot and,
    /// for the shooter, confirm a hit. Damage itself shows up as health in world updates.
    /// </summary>
    public sealed class Shot : IMessage
    {
        public Shot(uint tick, int shooterId, Vector2 from, Vector2 to, int hitPlayerId)
        {
            Tick = tick;
            ShooterId = shooterId;
            From = from;
            To = to;
            HitPlayerId = hitPlayerId;
        }

        /// <summary>The server tick the shooter's position belongs to, for drawing it at the right moment.</summary>
        public uint Tick { get; }
        public int ShooterId { get; }
        public Vector2 From { get; }

        /// <summary>Where the shot stopped: the player it hit, or its full range.</summary>
        public Vector2 To { get; }

        /// <summary>The player hit, or 0 for a miss.</summary>
        public int HitPlayerId { get; }

        public MessageType Type => MessageType.Shot;

        public void WriteBody(PacketWriter writer)
        {
            writer.WriteUInt32(Tick);
            writer.WriteInt32(ShooterId);
            writer.WriteFloat(From.X);
            writer.WriteFloat(From.Y);
            writer.WriteFloat(To.X);
            writer.WriteFloat(To.Y);
            writer.WriteInt32(HitPlayerId);
        }

        internal static bool TryRead(ref PacketReader reader, out Shot? message)
        {
            message = null;
            if (!reader.TryReadUInt32(out uint tick)) return false;
            if (!reader.TryReadInt32(out int shooter) || shooter <= 0) return false;
            if (!reader.TryReadFiniteFloat(out float fromX) || !reader.TryReadFiniteFloat(out float fromY)) return false;
            if (!reader.TryReadFiniteFloat(out float toX) || !reader.TryReadFiniteFloat(out float toY)) return false;
            if (!reader.TryReadInt32(out int hit) || hit < 0) return false;
            message = new Shot(tick, shooter, new Vector2(fromX, fromY), new Vector2(toX, toY), hit);
            return true;
        }
    }

    /// <summary>
    /// The name to show for a player. Sent once when they join (and, to a
    /// newcomer, once for everyone already there), so names aren't repeated
    /// 30 times a second in world updates.
    /// </summary>
    public sealed class PlayerInfo : IMessage
    {
        /// <summary>Usernames are at most 16 characters; guest names like "Guest 12" fit too.</summary>
        public const int MaxNameLength = 16;

        public PlayerInfo(int playerId, string name, bool isGuest)
        {
            if (playerId <= 0) throw new ArgumentOutOfRangeException(nameof(playerId));
            if (name.Length == 0 || name.Length > MaxNameLength) throw new ArgumentException("Bad name length.", nameof(name));
            PlayerId = playerId;
            Name = name;
            IsGuest = isGuest;
        }

        public int PlayerId { get; }
        public string Name { get; }

        /// <summary>Not logged in. Guest names contain a space, which usernames can't, so they never clash.</summary>
        public bool IsGuest { get; }

        public MessageType Type => MessageType.PlayerInfo;

        public void WriteBody(PacketWriter writer)
        {
            writer.WriteInt32(PlayerId);
            writer.WriteByte(IsGuest ? (byte)1 : (byte)0);
            writer.WriteAscii(Name, MaxNameLength);
        }

        internal static bool TryRead(ref PacketReader reader, out PlayerInfo? message)
        {
            message = null;
            if (!reader.TryReadInt32(out int id) || id <= 0) return false;
            if (!reader.TryReadByte(out byte guest) || guest > 1) return false;
            if (!reader.TryReadAscii(MaxNameLength, out string name) || name.Length == 0) return false;
            message = new PlayerInfo(id, name, guest == 1);
            return true;
        }

        public override bool Equals(object? obj) =>
            obj is PlayerInfo other && other.PlayerId == PlayerId && other.Name == Name && other.IsGuest == IsGuest;

        public override int GetHashCode() => HashCode.Combine(PlayerId, Name, IsGuest);
    }

    /// <summary>
    /// Which phase the match is in and the server tick it ends on. Sent when
    /// the phase changes and to each newcomer. Clients count down using the
    /// ticks in world updates, so no clock needs to be shared.
    /// </summary>
    public sealed class MatchState : IMessage
    {
        public MatchState(MatchPhase phase, uint phaseEndsAtTick)
        {
            Phase = phase;
            PhaseEndsAtTick = phaseEndsAtTick;
        }

        public MatchPhase Phase { get; }

        /// <summary>0 while waiting, which has no end time.</summary>
        public uint PhaseEndsAtTick { get; }

        public MessageType Type => MessageType.MatchState;

        public void WriteBody(PacketWriter writer)
        {
            writer.WriteByte((byte)Phase);
            writer.WriteUInt32(PhaseEndsAtTick);
        }

        internal static bool TryRead(ref PacketReader reader, out MatchState? message)
        {
            message = null;
            if (!reader.TryReadByte(out byte phase) || !Enum.IsDefined(typeof(MatchPhase), phase)) return false;
            if (!reader.TryReadUInt32(out uint endsAt)) return false;
            message = new MatchState((MatchPhase)phase, endsAt);
            return true;
        }

        public override bool Equals(object? obj) =>
            obj is MatchState other && other.Phase == Phase && other.PhaseEndsAtTick == PhaseEndsAtTick;

        public override int GetHashCode() => HashCode.Combine(Phase, PhaseEndsAtTick);
    }

    /// <summary>One line of the results board.</summary>
    public readonly struct ResultRow : IEquatable<ResultRow>
    {
        public ResultRow(int playerId, string name, int kills, int deaths, bool isGuest, bool leftEarly)
        {
            if (playerId <= 0) throw new ArgumentOutOfRangeException(nameof(playerId));
            if (name.Length == 0 || name.Length > PlayerInfo.MaxNameLength) throw new ArgumentException("Bad name length.", nameof(name));
            PlayerId = playerId;
            Name = name;
            Kills = Math.Min(Math.Max(kills, 0), ushort.MaxValue);
            Deaths = Math.Min(Math.Max(deaths, 0), ushort.MaxValue);
            IsGuest = isGuest;
            LeftEarly = leftEarly;
        }

        public int PlayerId { get; }

        /// <summary>Included because players who left have no <see cref="PlayerInfo"/> any more.</summary>
        public string Name { get; }

        public int Kills { get; }
        public int Deaths { get; }
        public bool IsGuest { get; }
        public bool LeftEarly { get; }

        public bool Equals(ResultRow other) =>
            PlayerId == other.PlayerId && Name == other.Name && Kills == other.Kills && Deaths == other.Deaths &&
            IsGuest == other.IsGuest && LeftEarly == other.LeftEarly;

        public override bool Equals(object? obj) => obj is ResultRow other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(PlayerId, Name, Kills, Deaths, IsGuest, LeftEarly);
    }

    /// <summary>The final scores when a match ends, best first.</summary>
    public sealed class MatchResults : IMessage
    {
        /// <summary>Enough for a full arena plus several who left; keeps the packet well under the size limit.</summary>
        public const int MaxRows = 12;

        private const byte GuestFlag = 1;
        private const byte LeftEarlyFlag = 2;

        public MatchResults(IReadOnlyList<ResultRow> rows, bool rated = true)
        {
            if (rows.Count > MaxRows) throw new ArgumentException($"At most {MaxRows} rows.", nameof(rows));
            Rows = rows;
            Rated = rated;
        }

        public IReadOnlyList<ResultRow> Rows { get; }

        /// <summary>False when the match ended early, too soon to count toward ratings.</summary>
        public bool Rated { get; }
        public MessageType Type => MessageType.MatchResults;

        public void WriteBody(PacketWriter writer)
        {
            writer.WriteByte(Rated ? (byte)1 : (byte)0);
            writer.WriteByte((byte)Rows.Count);
            foreach (var row in Rows)
            {
                writer.WriteInt32(row.PlayerId);
                writer.WriteUInt16((ushort)row.Kills);
                writer.WriteUInt16((ushort)row.Deaths);
                writer.WriteByte((byte)((row.IsGuest ? GuestFlag : 0) | (row.LeftEarly ? LeftEarlyFlag : 0)));
                writer.WriteAscii(row.Name, PlayerInfo.MaxNameLength);
            }
        }

        internal static bool TryRead(ref PacketReader reader, out MatchResults? message)
        {
            message = null;
            if (!reader.TryReadByte(out byte rated) || rated > 1) return false;
            if (!reader.TryReadByte(out byte count) || count > MaxRows) return false;

            var rows = new ResultRow[count];
            for (int i = 0; i < count; i++)
            {
                if (!reader.TryReadInt32(out int id) || id <= 0) return false;
                if (!reader.TryReadUInt16(out ushort kills) || !reader.TryReadUInt16(out ushort deaths)) return false;
                if (!reader.TryReadByte(out byte flags) || (flags & ~(GuestFlag | LeftEarlyFlag)) != 0) return false;
                if (!reader.TryReadAscii(PlayerInfo.MaxNameLength, out string name) || name.Length == 0) return false;
                rows[i] = new ResultRow(id, name, kills, deaths, (flags & GuestFlag) != 0, (flags & LeftEarlyFlag) != 0);
            }

            message = new MatchResults(rows, rated == 1);
            return true;
        }
    }

    /// <summary>A player disconnected, so clients should remove them.</summary>
    public sealed class PlayerLeft : IMessage
    {
        public PlayerLeft(int playerId) { PlayerId = playerId; }

        public int PlayerId { get; }
        public MessageType Type => MessageType.PlayerLeft;

        public void WriteBody(PacketWriter writer) => writer.WriteInt32(PlayerId);

        internal static bool TryRead(ref PacketReader reader, out PlayerLeft? message)
        {
            message = null;
            if (!reader.TryReadInt32(out int id) || id <= 0) return false;
            message = new PlayerLeft(id);
            return true;
        }
    }
}
