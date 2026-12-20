using System;
using System.Buffers.Binary;

namespace Arena.Shared.Protocol
{
    /// <summary>
    /// Reads values from untrusted bytes. Every read checks the length first
    /// and returns false instead of throwing, so a broken or malicious packet
    /// can never crash the server.
    /// </summary>
    public ref struct PacketReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _position;

        public PacketReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _position = 0;
        }

        public int Remaining => _data.Length - _position;

        /// <summary>Ignores whatever is left.</summary>
        public void SkipRest() => _position = _data.Length;

        public bool TryReadByte(out byte value)
        {
            value = 0;
            if (Remaining < 1) return false;
            value = _data[_position++];
            return true;
        }

        public bool TryReadUInt16(out ushort value)
        {
            value = 0;
            if (Remaining < 2) return false;
            value = BinaryPrimitives.ReadUInt16LittleEndian(_data.Slice(_position));
            _position += 2;
            return true;
        }

        public bool TryReadInt32(out int value)
        {
            value = 0;
            if (Remaining < 4) return false;
            value = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(_position));
            _position += 4;
            return true;
        }

        public bool TryReadUInt32(out uint value)
        {
            value = 0;
            if (Remaining < 4) return false;
            value = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(_position));
            _position += 4;
            return true;
        }

        /// <summary>
        /// Reads text written by <see cref="PacketWriter.WriteAscii"/>. Rejects
        /// anything longer than <paramref name="maxLength"/> or with bytes that
        /// aren't printable ASCII (control characters, other encodings).
        /// </summary>
        public bool TryReadAscii(int maxLength, out string value)
        {
            value = string.Empty;
            if (!TryReadByte(out byte length) || length > maxLength || Remaining < length)
                return false;

            var chars = new char[length];
            for (int i = 0; i < length; i++)
            {
                byte b = _data[_position + i];
                if (b < 0x20 || b > 0x7E)
                    return false;
                chars[i] = (char)b;
            }

            _position += length;
            value = new string(chars);
            return true;
        }

        /// <summary>Reads a float and rejects NaN and infinity, which would poison game math.</summary>
        public bool TryReadFiniteFloat(out float value)
        {
            value = 0f;
            if (!TryReadInt32(out int bits)) return false;
            float f = BitConverter.Int32BitsToSingle(bits);
            if (float.IsNaN(f) || float.IsInfinity(f)) return false;
            value = f;
            return true;
        }
    }
}
