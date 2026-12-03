using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using System.Threading.Channels;

namespace BaileysCSharp.Core.Socket.Client
{
    /// <summary>
    /// Single writer: the only caller of the transport send and of the Noise encoder, so the Noise write counter order
    /// always equals the wire order. Callers enqueue and await completion (bytes handed to the transport).
    /// </summary>
    internal sealed class OutboundWriter
    {
        private sealed record Item(byte[] Payload, Action? AfterEncode, CancellationToken Ct, TaskCompletionSource Tcs);

        private readonly Channel<Item> _channel = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Func<byte[], byte[]> _encode;
        private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _send;
        private readonly Func<bool> _isOpen;
        private readonly Action<Exception>? _onFatal;
        private readonly ILogger? _logger;

        public OutboundWriter(
            Func<byte[], byte[]> encode,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send,
            Func<bool> isOpen,
            Action<Exception>? onFatal = null,
            ILogger? logger = null)
        {
            _encode = encode;
            _send = send;
            _isOpen = isOpen;
            _onFatal = onFatal;
            _logger = logger;
        }

        /// <summary>
        /// Enqueues a payload (a plain or handshake payload before Noise is finished, an encoded node afterwards).
        /// <paramref name="afterEncode"/> runs on the writer loop between encoding and sending (used to finish the Noise
        /// handshake atomically with the client-finish frame). <paramref name="ct"/> only abandons the item if it has not been written yet.
        /// </summary>
        public Task SendAsync(byte[] payload, Action? afterEncode = null, CancellationToken ct = default)
        {
            if (!_isOpen())
            {
                return Task.FromException(PendingQueries.ClosedError());
            }

            var item = new Item(payload, afterEncode, ct, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (!_channel.Writer.TryWrite(item))
            {
                return Task.FromException(PendingQueries.ClosedError());
            }
            return item.Tcs.Task;
        }

        public async Task RunAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var item in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (item.Ct.IsCancellationRequested)
                    {
                        item.Tcs.TrySetCanceled(item.Ct);
                        continue;
                    }

                    try
                    {
                        var frame = _encode(item.Payload);
                        item.AfterEncode?.Invoke();
                        await _send(frame, ct).ConfigureAwait(false);
                        item.Tcs.TrySetResult();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        item.Tcs.TrySetException(PendingQueries.ClosedError());
                        break;
                    }
                    catch (Exception ex)
                    {
                        // a failed encode/send leaves the Noise counters and the wire out of sync: the connection is unusable
                        item.Tcs.TrySetException(ex);
                        _logger?.Error(ex, "outbound writer failed");
                        try { _onFatal?.Invoke(ex); } catch (Exception cb) { _logger?.Error(cb, "outbound fatal callback failed"); }
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
            finally
            {
                Complete();
            }
        }

        /// <summary>Rejects further sends and fails everything still queued.</summary>
        public void Complete()
        {
            _channel.Writer.TryComplete();
            while (_channel.Reader.TryRead(out var item))
            {
                item.Tcs.TrySetException(PendingQueries.ClosedError());
            }
        }
    }
}
