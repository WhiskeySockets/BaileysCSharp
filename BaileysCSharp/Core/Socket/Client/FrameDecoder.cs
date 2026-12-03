using BaileysCSharp.Core.Utils;

namespace BaileysCSharp.Core.Socket.Client
{
    /// <summary>
    /// Reassembles Noise frames (3-byte big-endian length prefix + payload) from an arbitrary byte stream:
    /// several frames per chunk, frames split over many chunks, frames larger than 64 KB.
    /// Amortised O(n): a single growable buffer with head/tail indices (no per-chunk concatenation).
    /// Not thread-safe; owned by the reader loop.
    /// </summary>
    internal sealed class FrameDecoder
    {
        private const int InitialCapacity = 4096;
        private const int ShrinkThreshold = 1 << 20;

        private byte[] _buffer = new byte[InitialCapacity];
        private int _head;
        private int _tail;

        public int Buffered => _tail - _head;

        public void Append(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            EnsureCapacity(data.Length);
            data.CopyTo(_buffer.AsSpan(_tail));
            _tail += data.Length;
        }

        /// <summary>Extracts the next complete frame payload (without the length prefix).</summary>
        public bool TryReadFrame(out byte[] frame)
        {
            frame = Array.Empty<byte>();
            if (Buffered < NoiseFrame.HeaderLength) return false;

            var length = NoiseFrame.ReadLength(_buffer.AsSpan(_head, NoiseFrame.HeaderLength));
            if (Buffered < NoiseFrame.HeaderLength + length) return false;

            frame = _buffer.AsSpan(_head + NoiseFrame.HeaderLength, length).ToArray();
            _head += NoiseFrame.HeaderLength + length;

            if (_head == _tail)
            {
                _head = _tail = 0;
                if (_buffer.Length > ShrinkThreshold)
                {
                    _buffer = new byte[InitialCapacity];
                }
            }
            return true;
        }

        private void EnsureCapacity(int extra)
        {
            if (_buffer.Length - _tail >= extra) return;

            var live = Buffered;
            if (_buffer.Length - live >= extra)
            {
                // enough room once consumed bytes are reclaimed
                Buffer.BlockCopy(_buffer, _head, _buffer, 0, live);
            }
            else
            {
                var grown = new byte[Math.Max(_buffer.Length * 2, live + extra)];
                Buffer.BlockCopy(_buffer, _head, grown, 0, live);
                _buffer = grown;
            }
            _head = 0;
            _tail = live;
        }
    }
}
