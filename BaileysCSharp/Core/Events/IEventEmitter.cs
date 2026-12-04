namespace BaileysCSharp.Core.Events
{
    /// <summary>Options of a subscription made through <see cref="IEventEmitter.On{T}(BaileysEvent{T}, Func{T, CancellationToken, Task}, SubscriptionOptions?)"/> or <see cref="IEventEmitter.Process(Func{EventBatch, CancellationToken, Task}, SubscriptionOptions?)"/>.</summary>
    public sealed record SubscriptionOptions(int QueueWarnThreshold = 10_000, string? Name = null);

    /// <summary>
    /// A buffer taken with <see cref="IEventEmitter.BeginBuffer"/>. Disposing it releases its hold; the last hold released flushes. A scope whose
    /// buffer was flushed in the meantime (explicit <see cref="IEventEmitter.Flush"/> or the safety flush) does nothing when disposed.
    /// </summary>
    public interface IBufferScope : IDisposable, IAsyncDisposable
    {
    }

    /// <summary>
    /// Port of Baileys' <c>BaileysBufferableEventEmitter</c> (<c>Utils/event-buffer.ts</c>). Handlers are never invoked while the emitter holds a
    /// lock and never on the emitting thread; a handler that throws is logged and does not affect other handlers; every subscription sees events in
    /// emit order.
    /// </summary>
    public interface IEventEmitter : IAsyncDisposable
    {
        /// <summary>Emits an event: thread safe, never blocks on user code, never throws. Bufferable events are held while <see cref="IsBuffering"/>.</summary>
        void Emit<T>(BaileysEvent<T> e, T payload) where T : class;

        /// <summary>Subscribes to every batch of events (Baileys <c>ev.process</c>). Dispose the result to unsubscribe.</summary>
        IDisposable Process(Func<EventBatch, CancellationToken, Task> handler, SubscriptionOptions? options = null);

        IDisposable Process(Func<EventBatch, Task> handler, SubscriptionOptions? options = null);

        IDisposable Process(Action<EventBatch> handler, SubscriptionOptions? options = null);

        /// <summary>Subscribes to one event. Dispose the result to unsubscribe.</summary>
        IDisposable On<T>(BaileysEvent<T> e, Func<T, CancellationToken, Task> handler, SubscriptionOptions? options = null) where T : class;

        IDisposable On<T>(BaileysEvent<T> e, Func<T, Task> handler, SubscriptionOptions? options = null) where T : class;

        IDisposable On<T>(BaileysEvent<T> e, Action<T> handler) where T : class;

        /// <summary>Starts buffering (nestable: every call adds one hold), <see cref="Flush"/> releases them all. A safety flush runs after 30 s.</summary>
        void Buffer();

        /// <summary>Releases all buffered events as one batch. Returns false (and does nothing) when not buffering.</summary>
        bool Flush();

        bool IsBuffering { get; }

        /// <summary>Buffers until the scope is disposed; ref-counted, so concurrent scopes (and the login buffer taken with <see cref="Buffer"/>) do not flush each other early.</summary>
        IBufferScope BeginBuffer();

        /// <summary>Buffers all events until the work completes (Baileys <c>createBufferedFunction</c>): flushes 100 ms after the last overlapping call finished.</summary>
        Func<Task<R>> CreateBufferedFunction<R>(Func<Task<R>> work);

        Func<A, Task<R>> CreateBufferedFunction<A, R>(Func<A, Task<R>> work);

        Func<A, B, Task<R>> CreateBufferedFunction<A, B, R>(Func<A, B, Task<R>> work);

        Func<A, B, C, Task<R>> CreateBufferedFunction<A, B, C, R>(Func<A, B, C, Task<R>> work);

        Func<Task> CreateBufferedFunction(Func<Task> work);

        Func<A, Task> CreateBufferedFunction<A>(Func<A, Task> work);

        /// <summary>Completes when every subscription has handled everything emitted so far. A handler must not await this (called from inside a handler it returns immediately).</summary>
        Task WaitForIdleAsync(CancellationToken ct = default);

        /// <summary>Baileys <c>bindWaitForEvent</c>: completes with the first payload of <paramref name="e"/> matching <paramref name="predicate"/>.</summary>
        Task<T> WaitForEvent<T>(BaileysEvent<T> e, Func<T, bool>? predicate = null, TimeSpan? timeout = null, CancellationToken ct = default) where T : class;
    }
}
