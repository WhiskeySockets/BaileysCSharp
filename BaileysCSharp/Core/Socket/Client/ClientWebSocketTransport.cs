using System.Net.WebSockets;

namespace BaileysCSharp.Core.Socket.Client
{
    /// <summary><see cref="IWebSocketTransport"/> over <see cref="ClientWebSocket"/>.</summary>
    internal sealed class ClientWebSocketTransport : IWebSocketTransport
    {
        private readonly ClientWebSocket _ws = new();

        public bool IsOpen => _ws.State == WebSocketState.Open;

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            foreach (var header in headers)
            {
                _ws.Options.SetRequestHeader(header.Key, header.Value);
            }
            return _ws.ConnectAsync(uri, ct);
        }

        public async ValueTask<TransportReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken ct)
        {
            var result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            return new TransportReceiveResult(result.Count, result.EndOfMessage, result.MessageType == WebSocketMessageType.Close);
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
            => _ws.SendAsync(data, WebSocketMessageType.Binary, true, ct);

        public Task CloseAsync(CancellationToken ct)
        {
            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                return _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Bye", ct);
            }
            return Task.CompletedTask;
        }

        public void Abort() => _ws.Abort();

        public void Dispose()
        {
            _ws.Abort();
            _ws.Dispose();
        }
    }
}
