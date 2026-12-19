using System;
using System.Collections.Generic;
using System.Numerics;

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
    }

    public enum RejectReason : byte
    {
        ServerFull = 1,
        WrongVersion = 2,
    }

    /// <summary>A message that can be turned into bytes.</summary>
    public interface IMessage
    {
        MessageType Type { get; }
        void WriteBody(PacketWriter writer);
    }

    /// <summary>Client asks to join. The version stops old clients talking to a newer server.</summary>
    public sealed class JoinRequest : IMessage
    {
        public JoinRequest(ushort protocolVersion) { ProtocolVersion = protocolVersion; }

        public ushort ProtocolVersion { get; }
        public MessageType Type => MessageType.JoinRequest;

        public void WriteBody(PacketWriter writer) => writer.WriteUInt16(ProtocolVersion);

        internal static bool TryRead(ref PacketReader reader, out JoinRequest? message)
        {
            message = null;
            if (!reader.TryReadUInt16(out ushort version)) return false;
            message = new JoinRequest(version);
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

        private readonly InputFlags[] _inputs;

        /// <summary>A single input.</summary>
        public InputMessage(uint sequence, InputFlags input)
            : this(sequence, new[] { input })
        {
        }

        /// <param name="sequence">Sequence number of the newest input.</param>
        /// <param name="newestFirst">Inputs for <paramref name="sequence"/>, sequence - 1, and so on.</param>
        public InputMessage(uint sequence, IReadOnlyList<InputFlags> newestFirst)
        {
            if (newestFirst.Count < 1 || newestFirst.Count > MaxInputs)
                throw new ArgumentOutOfRangeException(nameof(newestFirst), $"Must hold 1 to {MaxInputs} inputs.");
            if (newestFirst.Count > sequence)
                throw new ArgumentOutOfRangeException(nameof(newestFirst), "Sequence numbers start at 1.");

            Sequence = sequence;
            _inputs = new InputFlags[newestFirst.Count];
            for (int i = 0; i < _inputs.Length; i++)
                _inputs[i] = newestFirst[i];
        }

        /// <summary>Sequence number of the newest input.</summary>
        public uint Sequence { get; }

        /// <summary>The newest input.</summary>
        public InputFlags Input => _inputs[0];

        /// <summary>Inputs newest first: index i belongs to sequence number <c>Sequence - i</c>.</summary>
        public IReadOnlyList<InputFlags> Inputs => _inputs;

        public MessageType Type => MessageType.Input;

        public void WriteBody(PacketWriter writer)
        {
            writer.WriteUInt32(Sequence);
            writer.WriteByte((byte)_inputs.Length);
            foreach (var input in _inputs)
                writer.WriteByte((byte)input);
        }

        internal static bool TryRead(ref PacketReader reader, out InputMessage? message)
        {
            message = null;
            if (!reader.TryReadUInt32(out uint sequence)) return false;
            if (!reader.TryReadByte(out byte count) || count < 1 || count > MaxInputs || count > sequence) return false;

            var inputs = new InputFlags[count];
            for (int i = 0; i < count; i++)
            {
                if (!reader.TryReadByte(out byte input)) return false;
                inputs[i] = (InputFlags)input;
            }

            message = new InputMessage(sequence, inputs);
            return true;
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
        public PlayerState(int id, Vector2 position, uint lastInputSequence)
        {
            Id = id;
            Position = position;
            LastInputSequence = lastInputSequence;
        }

        public int Id { get; }
        public Vector2 Position { get; }

        /// <summary>
        /// The newest input the server has applied for this player. The player's own
        /// client uses it to replay the inputs the server hasn't applied yet.
        /// </summary>
        public uint LastInputSequence { get; }

        public bool Equals(PlayerState other) =>
            Id == other.Id && Position == other.Position && LastInputSequence == other.LastInputSequence;

        public override bool Equals(object? obj) => obj is PlayerState other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Id, Position, LastInputSequence);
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
                players[i] = new PlayerState(id, new Vector2(x, y), lastInput);
            }

            message = new WorldUpdate(tick, players);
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
