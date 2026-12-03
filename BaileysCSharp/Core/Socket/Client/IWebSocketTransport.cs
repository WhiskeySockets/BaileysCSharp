namespace BaileysCSharp.Core.Socket.Client
{
    /// <summary>Result of one transport receive call. Noise framing is a byte stream, so message boundaries are informational only.</summary>
    internal readonly record struct TransportReceiveResult(int Count, bool EndOfMessage, bool IsClose);

    /// <summary>
    /// Minimal WebSocket abstraction used by <see cref="SocketConnection"/> so the reader, writer, dispatcher and
    /// query logic can be tested without a network (Baileys: Socket/Client/websocket.ts).
    /// Send must only ever be called by one caller at a time (the single writer loop).
    /// </summary>
    internal interface IWebSocketTransport : IDisposable
    {
        bool IsOpen { get; }
        Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
        ValueTask<TransportReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken ct);
        ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
        /// <summary>Starts the closing handshake (sends the close frame). Does not wait for the peer.</summary>
        Task CloseAsync(CancellationToken ct);
        void Abort();
    }
}
