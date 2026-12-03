using BaileysCSharp.Core.Socket.Client;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>In-memory <see cref="IWebSocketTransport"/>: tests push "WS messages" and inspect what was sent.</summary>
    internal sealed class FakeTransport : IWebSocketTransport
    {
        private readonly Channel<byte[]?> _incoming = Channel.CreateUnbounded<byte[]?>();
        private byte[]? _carry;
        private int _carryOffset;
        private int _inSend;

        public ConcurrentQueue<byte[]> Sent { get; } = new();
        public bool IsOpen { get; set; } = true;
        /// <summary>Set when SendAsync was entered while another send was still running (not allowed).</summary>
        public bool ConcurrentSendDetected { get; private set; }
        public int ReceiveCalls;
        public bool Aborted { get; private set; }

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct) => Task.CompletedTask;

        /// <summary>Delivers one WebSocket message.</summary>
        public void Push(byte[] message) => _incoming.Writer.TryWrite(message);

        public void PushClose() => _incoming.Writer.TryWrite(null);

        public void FailReceive(Exception ex) => _incoming.Writer.TryComplete(ex);

        public async ValueTask<TransportReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken ct)
        {
            Interlocked.Increment(ref ReceiveCalls);
            if (_carry == null)
            {
                byte[]? message;
                try
                {
                    message = await _incoming.Reader.ReadAsync(ct).ConfigureAwait(false);
                }
                catch (ChannelClosedException ex) when (ex.InnerException != null)
                {
                    throw ex.InnerException;
                }
                if (message == null)
                {
                    IsOpen = false;
                    return new TransportReceiveResult(0, true, true);
                }
                _carry = message;
                _carryOffset = 0;
            }

            var count = Math.Min(buffer.Length, _carry.Length - _carryOffset);
            _carry.AsMemory(_carryOffset, count).CopyTo(buffer);
            _carryOffset += count;
            var end = _carryOffset == _carry.Length;
            if (end) _carry = null;
            return new TransportReceiveResult(count, end, false);
        }

        public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _inSend, 1) == 1) ConcurrentSendDetected = true;
            try
            {
                await Task.Yield(); // widen the window in which a concurrent sender would be detected
                Sent.Enqueue(data.ToArray());
            }
            finally
            {
                Volatile.Write(ref _inSend, 0);
            }
        }

        public Task CloseAsync(CancellationToken ct)
        {
            // like a real peer: answer our close frame with its own
            PushClose();
            return Task.CompletedTask;
        }

        public void Abort()
        {
            Aborted = true;
            IsOpen = false;
        }

        public void Dispose() => Abort();

        public static byte[] Frame(byte[] payload)
        {
            var frame = new byte[3 + payload.Length];
            Core.Utils.NoiseFrame.WriteLength(payload.Length, frame);
            payload.CopyTo(frame, 3);
            return frame;
        }
    }
}
