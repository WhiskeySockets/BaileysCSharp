using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.WABinary;
using System.Threading.Channels;

namespace BaileysCSharp.Core.Socket.Client
{
    /// <summary>
    /// One physical connection: transport + cancellable reader loop (framing and decode) + ordered dispatcher
    /// (<see cref="Channel{T}"/> of nodes) + single outbound writer. Replaces the old WebSocketClient/AbstractSocketClient.
    ///
    /// Reader: receive -> <see cref="FrameDecoder"/> -> decode (Noise) -> inline hook (handshake/query completion, never blocks)
    /// -> enqueue. Dispatcher: awaits the handler of each node strictly in arrival order; handler exceptions are logged and never end the loop.
    /// </summary>
    internal sealed class SocketConnection : IDisposable
    {
        private const int ReceiveBufferSize = 16 * 1024;

        private readonly IWebSocketTransport _transport;
        private readonly Func<byte[], BinaryNode> _decodeFrame;
        private readonly Func<BinaryNode, Task> _dispatch;
        private readonly Func<BinaryNode, bool>? _onFrame;
        private readonly Action<Exception>? _onClosed;
        private readonly ILogger? _logger;
        private readonly CancellationTokenSource _cts = new();
        private readonly Channel<BinaryNode> _inbound = Channel.CreateUnbounded<BinaryNode>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private readonly FrameDecoder _decoder = new();
        private readonly OutboundWriter _writer;
        private Task _readerTask = Task.CompletedTask;
        private Task _dispatcherTask = Task.CompletedTask;
        private Task _writerTask = Task.CompletedTask;
        private int _stopRequested;
        private int _closedNotified;
        private int _started;

        /// <param name="decodeFrame">Turns one raw frame payload into a node (Noise decrypt + binary decode). May throw: that ends the connection.</param>
        /// <param name="encodeFrame">Turns a payload into wire bytes (Noise encrypt + length prefix). Only called from the writer loop.</param>
        /// <param name="dispatch">Ordered, awaited handler for every node.</param>
        /// <param name="onFrame">Runs inline on the reader loop for every node (must not block); return true to consume the node.</param>
        /// <param name="onClosed">Invoked at most once when the connection ends for a reason other than <see cref="StopAsync"/>.</param>
        public SocketConnection(
            IWebSocketTransport transport,
            Func<byte[], BinaryNode> decodeFrame,
            Func<byte[], byte[]> encodeFrame,
            Func<BinaryNode, Task> dispatch,
            Func<BinaryNode, bool>? onFrame = null,
            Action<Exception>? onClosed = null,
            ILogger? logger = null)
        {
            _transport = transport;
            _decodeFrame = decodeFrame;
            _dispatch = dispatch;
            _onFrame = onFrame;
            _onClosed = onClosed;
            _logger = logger;
            _writer = new OutboundWriter(encodeFrame, (data, ct) => _transport.SendAsync(data, ct), () => IsOpen, NotifyClosed, logger);
        }

        public CancellationToken Token => _cts.Token;

        public bool IsOpen => Volatile.Read(ref _stopRequested) == 0 && _transport.IsOpen;

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => _transport.ConnectAsync(uri, headers, ct);

        /// <summary>Starts the reader, dispatcher and writer loops. The transport must be connected.</summary>
        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) == 1) return;
            _writerTask = Task.Run(() => _writer.RunAsync(_cts.Token));
            _dispatcherTask = Task.Run(() => DispatchLoopAsync(_cts.Token));
            _readerTask = Task.Run(() => ReadLoopAsync(_cts.Token));
        }

        public Task SendAsync(byte[] payload, Action? afterEncode = null, CancellationToken ct = default)
            => _writer.SendAsync(payload, afterEncode, ct);

        private async Task ReadLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[ReceiveBufferSize];
            Exception? failure = null;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var result = await _transport.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.IsClose)
                    {
                        failure = new Boom("Connection Terminated", new BoomData(428));
                        break;
                    }

                    // the binary protocol uses its own framing on top of the WS messages: frames may be
                    // split over several messages and several frames may share one message
                    _decoder.Append(buffer.AsSpan(0, result.Count));
                    while (_decoder.TryReadFrame(out var frame))
                    {
                        // decode strictly sequentially: the Noise read counter is order dependent
                        var node = _decodeFrame(frame);
                        if (_onFrame != null && _onFrame(node))
                        {
                            continue;
                        }
                        _inbound.Writer.TryWrite(node);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // stopping
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                _inbound.Writer.TryComplete();
            }

            if (failure != null && !ct.IsCancellationRequested && Volatile.Read(ref _stopRequested) == 0)
            {
                _logger?.Error(failure, "receive loop ended");
                NotifyClosed(failure);
            }
        }

        private async Task DispatchLoopAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var node in _inbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (Volatile.Read(ref _stopRequested) != 0) break;
                    try
                    {
                        await _dispatch(node).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger?.Error(ex, $"unhandled exception while dispatching '{node.tag}'");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
        }

        private void NotifyClosed(Exception reason)
        {
            if (Volatile.Read(ref _stopRequested) != 0) return;
            if (Interlocked.Exchange(ref _closedNotified, 1) == 1) return;
            try
            {
                _onClosed?.Invoke(reason);
            }
            catch (Exception ex)
            {
                _logger?.Error(ex, "connection closed callback failed");
            }
        }

        /// <summary>
        /// Graceful stop: reject new sends, start the close handshake, give the reader <paramref name="timeout"/> to see the
        /// peer's close, then cancel and join every loop. Idempotent.
        /// </summary>
        public async Task StopAsync(TimeSpan timeout)
        {
            if (Interlocked.Exchange(ref _stopRequested, 1) == 1) return;

            _writer.Complete();
            try
            {
                using var closeCts = new CancellationTokenSource(timeout);
                await _transport.CloseAsync(closeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.Trace($"transport close failed: {ex.Message}");
                _transport.Abort();
            }

            try
            {
                await _readerTask.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // peer did not answer the close in time
            }

            _cts.Cancel();
            _transport.Abort();
            try
            {
                await Task.WhenAll(_readerTask, _dispatcherTask, _writerTask).WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.Trace($"connection loops did not stop cleanly: {ex.Message}");
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _stopRequested, 1);
            _writer.Complete();
            _cts.Cancel();
            _transport.Dispose();
            _cts.Dispose();
        }
    }
}
