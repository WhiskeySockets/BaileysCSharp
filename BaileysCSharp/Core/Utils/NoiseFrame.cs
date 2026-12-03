namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// The WhatsApp noise transport frames every message with a 3-byte big-endian length prefix
    /// (Baileys: <c>frame.writeUInt8(len >> 16, 0); frame.writeUInt16BE(len &amp; 0xffff, 1)</c>).
    /// </summary>
    public static class NoiseFrame
    {
        public const int HeaderLength = 3;
        public const int MaxPayloadLength = 0xFFFFFF;

        /// <summary>Reads the payload length from the first 3 bytes of <paramref name="header"/>.</summary>
        public static int ReadLength(ReadOnlySpan<byte> header)
        {
            if (header.Length < HeaderLength)
                throw new ArgumentException("Need at least 3 bytes to read a frame length", nameof(header));
            return header[0] << 16 | header[1] << 8 | header[2];
        }

        /// <summary>Writes <paramref name="length"/> as 3 big-endian bytes into <paramref name="destination"/>.</summary>
        public static void WriteLength(int length, Span<byte> destination)
        {
            if (length < 0 || length > MaxPayloadLength)
                throw new ArgumentOutOfRangeException(nameof(length), "Frame length must fit in 3 bytes");
            if (destination.Length < HeaderLength)
                throw new ArgumentException("Need at least 3 bytes to write a frame length", nameof(destination));
            destination[0] = (byte)(length >> 16);
            destination[1] = (byte)(length >> 8);
            destination[2] = (byte)length;
        }
    }
}
