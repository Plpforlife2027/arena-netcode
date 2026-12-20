using System;
using System.Buffers.Binary;

namespace Arena.Shared.Protocol
{
    /// <summary>
    /// Writes values into a growing byte array, little-endian.
    /// Written by hand instead of using JSON so packets stay tiny and the
    /// exact byte layout is under our control.
    /// </summary>
    public sealed class PacketWriter
    {
        private byte[] _buffer;
        private int _length;

        public PacketWriter(int initialCapacity = 64)
        {
            _buffer = new byte[Math.Max(16, initialCapacity)];
        }

        public int Length => _length;

        public void WriteByte(byte value)
        {
            Ensure(1);
            _buffer[_length++] = value;
        }

        /// <summary>
        /// Writes short text: a length byte, then one byte per character.
        /// Only printable ASCII is allowed, which is all tokens and names use.
        /// </summary>
        public void WriteAscii(string text, int maxLength)
        {
            if (text.Length > maxLength || text.Length > byte.MaxValue)
                throw new ArgumentException($"Text is longer than {maxLength} characters.", nameof(text));

            WriteByte((byte)text.Length);
            foreach (char c in text)
            {
                if (c < 0x20 || c > 0x7E)
                    throw new ArgumentException("Only printable ASCII can be sent.", nameof(text));
                WriteByte((byte)c);
            }
        }

        public void WriteUInt16(ushort value)
        {
            Ensure(2);
            BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_length), value);
            _length += 2;
        }

        public void WriteInt32(int value)
        {
            Ensure(4);
            BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_length), value);
            _length += 4;
        }

        public void WriteUInt32(uint value)
        {
            Ensure(4);
            BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), value);
            _length += 4;
        }

        public void WriteFloat(float value) => WriteInt32(BitConverter.SingleToInt32Bits(value));

        public byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();

        private void Ensure(int extra)
        {
            if (_length + extra <= _buffer.Length)
                return;

            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + extra));
        }
    }
}
