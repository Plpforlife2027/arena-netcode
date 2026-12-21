using System;

namespace Arena.Shared.Protocol
{
    /// <summary>Turns messages into bytes and back.</summary>
    public static class Packets
    {
        /// <summary>Bump this whenever any message layout changes.</summary>
        public const ushort ProtocolVersion = 7;

        /// <summary>Anything bigger can't be a valid message, so it's dropped unread.</summary>
        public const int MaxPacketSize = 512;

        public static byte[] Encode(IMessage message)
        {
            var writer = new PacketWriter();
            writer.WriteByte((byte)message.Type);
            message.WriteBody(writer);
            return writer.ToArray();
        }

        /// <summary>
        /// Decodes one packet. Returns false for anything malformed: empty,
        /// too big, unknown type, cut short, bad values or extra bytes at the end.
        /// Never throws.
        /// </summary>
        public static bool TryDecode(ReadOnlySpan<byte> data, out IMessage? message)
        {
            message = null;
            if (data.Length == 0 || data.Length > MaxPacketSize)
                return false;

            var reader = new PacketReader(data);
            reader.TryReadByte(out byte type);

            bool ok;
            switch ((MessageType)type)
            {
                case MessageType.JoinRequest:
                    ok = JoinRequest.TryRead(ref reader, out var join); message = join; break;
                case MessageType.Input:
                    ok = InputMessage.TryRead(ref reader, out var input); message = input; break;
                case MessageType.Welcome:
                    ok = Welcome.TryRead(ref reader, out var welcome); message = welcome; break;
                case MessageType.JoinRejected:
                    ok = JoinRejected.TryRead(ref reader, out var rejected); message = rejected; break;
                case MessageType.WorldUpdate:
                    ok = WorldUpdate.TryRead(ref reader, out var update); message = update; break;
                case MessageType.PlayerLeft:
                    ok = PlayerLeft.TryRead(ref reader, out var left); message = left; break;
                case MessageType.PlayerInfo:
                    ok = PlayerInfo.TryRead(ref reader, out var info); message = info; break;
                case MessageType.MatchState:
                    ok = MatchState.TryRead(ref reader, out var state); message = state; break;
                case MessageType.MatchResults:
                    ok = MatchResults.TryRead(ref reader, out var results); message = results; break;
                case MessageType.Shot:
                    ok = Shot.TryRead(ref reader, out var shot); message = shot; break;
                default:
                    ok = false; break;
            }

            // Extra bytes mean the sender and we disagree on the layout: reject.
            if (!ok || reader.Remaining != 0)
            {
                message = null;
                return false;
            }

            return true;
        }
    }
}
