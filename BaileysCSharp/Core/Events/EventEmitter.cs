#pragma warning disable CS0618 // the legacy stores are obsolete, the emitter still owns them
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events.Stores;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using BaileysCSharp.Core.Types;
using Proto;

namespace BaileysCSharp.Core.Events
{
    /// <summary>
    /// Event emitter with Baileys' event buffer (<c>makeEventBuffer</c>). See <see cref="IEventEmitter"/> for the delivery guarantees.
    /// The <c>Contacts</c>, <c>Message</c>, ... members are the legacy per-type stores, kept as adapters over this emitter.
    /// </summary>
    public class EventEmitter : IEventEmitter, IDisposable
    {
        private const int MaxHistoryCacheSize = 10_000;
        private static readonly TimeSpan BufferTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan DebouncedFlushDelay = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

        // set while a subscription handler runs: awaiting WaitForIdleAsync from inside a handler would wait for itself
        private static readonly AsyncLocal<EventEmitter?> currentHandlerOwner = new();

        private readonly object gate = new();
        private readonly object subscriptionLock = new();
        private readonly TimeProvider time;
        private readonly HashSet<string> historyCache = new();
        private readonly CancellationTokenSource handlerCts = new();

        private Subscriber[] subscribers = Array.Empty<Subscriber>();
        private Tap[] taps = Array.Empty<Tap>();

        private BufferedEventData data = new();
        private bool isBuffering;
        private int bufferCount;
        private long bufferEpoch;
        private ITimer? bufferTimer;
        private ITimer? flushPendingTimer;
        private ITimer? singleBufferTimer;
        private bool disposed;

        private readonly object idleLock = new();
        private int inflight;
        private TaskCompletionSource idle = CompletedIdle();

        public ILogger Logger { get; }

        /// <summary>Raised (outside any lock) when a subscription handler threw. Never throws itself.</summary>
        public event EventHandler<Exception>? HandlerError;

        public ContactsEventStore Contacts { get; }
        public MessageHistoryEventStore MessageHistory { get; }
        public ChatEventStore Chats { get; }
        public ConnectionEventStore Connection { get; }
        public AuthEventStore Auth { get; }
        public MessagingEventStore Message { get; }
        public PresenceEventStore Presence { get; }
        public MessageReceiptEventStore Receipt { get; }
        public ReactionEventStore Reaction { get; }
        public GroupParticipantEventStore GroupParticipant { get; }
        public GroupMetaDataEventStore Group { get; }
        public NewsletterMetaDataEventStore Newsletter { get; }
        public SyncDataEventStore SyncData { get; }

        public EventEmitter(ILogger logger, TimeProvider? timeProvider = null)
        {
            Logger = logger;
            time = timeProvider ?? TimeProvider.System;

            Contacts = new ContactsEventStore(this);
            MessageHistory = new MessageHistoryEventStore(this);
            Chats = new ChatEventStore(this);
            Connection = new ConnectionEventStore(this);
            Auth = new AuthEventStore(this);
            Message = new MessagingEventStore(this);
            Presence = new PresenceEventStore(this);
            Receipt = new MessageReceiptEventStore(this);
            Reaction = new ReactionEventStore(this);
            GroupParticipant = new GroupParticipantEventStore(this);
            Group = new GroupMetaDataEventStore(this);
            Newsletter = new NewsletterMetaDataEventStore(this);
            SyncData = new SyncDataEventStore(this);
        }

        private static TaskCompletionSource CompletedIdle()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.SetResult();
            return tcs;
        }

        // ---- subscriptions --------------------------------------------------------------------------------------------------

        public IDisposable Process(Func<EventBatch, CancellationToken, Task> handler, SubscriptionOptions? options = null)
        {
            return AddSubscriber(new Subscriber(this, null, handler, options ?? new SubscriptionOptions()));
        }

        public IDisposable Process(Func<EventBatch, Task> handler, SubscriptionOptions? options = null)
        {
            return Process((batch, _) => handler(batch), options);
        }

        public IDisposable Process(Action<EventBatch> handler, SubscriptionOptions? options = null)
        {
            return Process((batch, _) =>
            {
                handler(batch);
                return Task.CompletedTask;
            }, options);
        }

        public IDisposable On<T>(BaileysEvent<T> e, Func<T, CancellationToken, Task> handler, SubscriptionOptions? options = null) where T : class
        {
            return AddSubscriber(new Subscriber(this, e, (batch, ct) =>
            {
                var payload = batch.Get(e);
                return payload == null ? Task.CompletedTask : handler(payload, ct);
            }, options ?? new SubscriptionOptions()));
        }

        public IDisposable On<T>(BaileysEvent<T> e, Func<T, Task> handler, SubscriptionOptions? options = null) where T : class
        {
            return On(e, (payload, _) => handler(payload), options);
        }

        public IDisposable On<T>(BaileysEvent<T> e, Action<T> handler) where T : class
        {
            return On(e, (payload, _) =>
            {
                handler(payload);
                return Task.CompletedTask;
            });
        }

        /// <summary>
        /// Internal synchronous listener: invoked on the emitting thread right after the emitter released its lock, so protocol code can react
        /// in the same order as Baileys' synchronous <c>ev.on</c> (for example start buffering on <c>receivedPendingNotifications</c>).
        /// Exceptions are logged and isolated.
        /// </summary>
        internal IDisposable OnSync<T>(BaileysEvent<T> e, Action<T> handler) where T : class
        {
            var tap = new Tap(e, payload => handler((T)payload));
            lock (subscriptionLock)
            {
                taps = taps.Append(tap).ToArray();
            }
            return new Unsubscribe(() =>
            {
                lock (subscriptionLock)
                {
                    taps = taps.Where(x => x != tap).ToArray();
                }
            });
        }

        private IDisposable AddSubscriber(Subscriber subscriber)
        {
            lock (subscriptionLock)
            {
                subscribers = subscribers.Append(subscriber).ToArray();
            }
            return new Unsubscribe(() =>
            {
                subscriber.Dispose();
                lock (subscriptionLock)
                {
                    subscribers = subscribers.Where(x => x != subscriber).ToArray();
                }
            });
        }

        private sealed class Unsubscribe(Action action) : IDisposable
        {
            private Action? action = action;
            public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
        }

        private sealed class Tap(BaileysEvent e, Action<object> handler)
        {
            public BaileysEvent Event { get; } = e;
            public Action<object> Handler { get; } = handler;
        }

        // ---- emit -----------------------------------------------------------------------------------------------------------

        public void Emit<T>(BaileysEvent<T> e, T payload) where T : class
        {
            List<(Tap Tap, object Payload)>? pendingTaps = null;
            lock (gate)
            {
                if (disposed)
                    return;

                // a different type than what is buffered: release the buffered upserts first so `append` events do not overshadow `notify` ones
                if (ReferenceEquals(e, BaileysEvents.MessagesUpsert) && payload is MessageEventModel upsert)
                    ReleaseUpsertsOfOtherType(upsert.Type, ref pendingTaps);

                if (isBuffering && e.Bufferable)
                {
                    try
                    {
                        data.Append(e, payload, historyCache, Logger);
                        if (payload is MessagesDeleteAll)
                            Dispatch(EventBatch.Single(e, payload), ref pendingTaps); // the delete-all form is passed through as well
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, $"error while buffering '{e.Name}', emitting it unbuffered");
                        Dispatch(EventBatch.Single(e, payload), ref pendingTaps);
                    }
                }
                else
                {
                    Dispatch(EventBatch.Single(e, payload), ref pendingTaps);
                }
            }
            RunTaps(pendingTaps);
        }

        private void ReleaseUpsertsOfOtherType(MessageEventType incomingType, ref List<(Tap, object)>? pendingTaps)
        {
            if (data.MessageUpserts.Count == 0)
                return;

            var existing = data.MessageUpserts.Values.ToList();
            var bufferedType = existing[0].Type;
            if (bufferedType == incomingType)
                return;

            Logger.Debug(new { bufferedType, newType = incomingType }, "messages.upsert type mismatch, emitting buffered messages");
            Dispatch(EventBatch.Single(BaileysEvents.MessagesUpsert, new MessageEventModel(bufferedType, existing.Select(x => x.Message).ToArray())), ref pendingTaps);
            data.MessageUpserts.Clear();
        }

        /// <summary>Hands a batch to every subscription's queue (no user code runs here) and collects the synchronous taps to run after the lock.</summary>
        private void Dispatch(EventBatch batch, ref List<(Tap, object)>? pendingTaps)
        {
            foreach (var subscriber in Volatile.Read(ref subscribers))
                subscriber.Enqueue(batch);

            foreach (var tap in Volatile.Read(ref taps))
            {
                foreach (var item in batch.Items)
                {
                    if (ReferenceEquals(item.Key, tap.Event))
                        (pendingTaps ??= new()).Add((tap, item.Value));
                }
            }
        }

        private void RunTaps(List<(Tap Tap, object Payload)>? pendingTaps)
        {
            if (pendingTaps == null)
                return;
            foreach (var (tap, payload) in pendingTaps)
            {
                try
                {
                    tap.Handler(payload);
                }
                catch (Exception ex)
                {
                    ReportHandlerError(ex, tap.Event.Name);
                }
            }
        }

        internal void ReportHandlerError(Exception ex, string? name)
        {
            try
            {
                Logger.Error(ex, $"event handler '{name}' failed");
                HandlerError?.Invoke(this, ex);
            }
            catch
            {
                // reporting must never throw
            }
        }

        // ---- buffering ------------------------------------------------------------------------------------------------------

        public bool IsBuffering
        {
            get
            {
                lock (gate) return isBuffering;
            }
        }

        public void Buffer()
        {
            lock (gate)
            {
                BufferCore();
            }
        }

        private void BufferCore()
        {
            if (disposed)
                return;
            if (!isBuffering)
            {
                Logger.Debug("Event buffer activated");
                isBuffering = true;
                bufferCount = 0;
                bufferTimer?.Dispose();
                bufferTimer = time.CreateTimer(OnBufferTimeout, null, BufferTimeout, Timeout.InfiniteTimeSpan);
            }

            // always increment the count when requested
            bufferCount++;
        }

        private void OnBufferTimeout(object? state)
        {
            List<(Tap, object)>? pendingTaps = null;
            lock (gate)
            {
                if (!isBuffering)
                    return;
                Logger.Warn("Buffer timeout reached, auto-flushing");
                FlushCore(ref pendingTaps);
            }
            RunTaps(pendingTaps);
        }

        /// <summary>Releases all buffered events. <paramref name="force"/> is kept for source compatibility and has no effect: a flush always releases every hold.</summary>
        public bool Flush(bool force = false)
        {
            return Flush();
        }

        public bool Flush()
        {
            List<(Tap, object)>? pendingTaps = null;
            bool flushed;
            lock (gate)
            {
                flushed = FlushCore(ref pendingTaps);
            }
            RunTaps(pendingTaps);
            return flushed;
        }

        private bool FlushCore(ref List<(Tap, object)>? pendingTaps)
        {
            if (!isBuffering)
                return false;

            Logger.Debug(new { bufferCount }, "Flushing event buffer");
            isBuffering = false;
            bufferCount = 0;
            bufferEpoch++;

            bufferTimer?.Dispose();
            bufferTimer = null;
            flushPendingTimer?.Dispose();
            singleBufferTimer?.Dispose();
            singleBufferTimer = null;
            flushPendingTimer = null;

            if (historyCache.Count > MaxHistoryCacheSize)
            {
                Logger.Debug(new { cacheSize = historyCache.Count }, "Clearing history cache");
                historyCache.Clear();
            }

            // conditional chat updates whose condition is not decidable yet survive the flush
            var next = new BufferedEventData();
            var conditionalLeft = 0;
            foreach (var pair in data.TakeConditionalChatUpdates())
            {
                next.ChatUpdates.Set(pair.Key, pair.Value);
                conditionalLeft++;
            }

            var batch = data.Consolidate();
            data = next;
            if (batch != null)
                Dispatch(batch, ref pendingTaps);

            Logger.Trace(new { conditionalChatUpdatesLeft = conditionalLeft }, "released buffered events");
            return true;
        }

        public IBufferScope BeginBuffer()
        {
            lock (gate)
            {
                BufferCore();
                return new BufferScope(this, bufferEpoch);
            }
        }

        private void EndScope(long epoch)
        {
            List<(Tap, object)>? pendingTaps = null;
            lock (gate)
            {
                // the buffer this scope joined was already flushed: its hold is gone
                if (!isBuffering || epoch != bufferEpoch)
                    return;
                bufferCount = Math.Max(0, bufferCount - 1);
                if (bufferCount == 0)
                    FlushCore(ref pendingTaps);
            }
            RunTaps(pendingTaps);
        }

        private sealed class BufferScope(EventEmitter owner, long epoch) : IBufferScope
        {
            private int released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref released, 1) == 0)
                    owner.EndScope(epoch);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private async Task<R> RunBuffered<R>(Func<Task<R>> work)
        {
            Buffer();
            try
            {
                var result = await work().ConfigureAwait(false);

                // if this is the only buffer, flush after a small delay so nested buffers can join
                lock (gate)
                {
                    if (bufferCount == 1)
                    {
                        singleBufferTimer?.Dispose();
                        singleBufferTimer = time.CreateTimer(OnSingleBufferDelay, null, DebouncedFlushDelay, Timeout.InfiniteTimeSpan);
                    }
                }

                return result;
            }
            finally
            {
                lock (gate)
                {
                    bufferCount = Math.Max(0, bufferCount - 1);
                    if (bufferCount == 0 && flushPendingTimer == null && !disposed)
                        flushPendingTimer = time.CreateTimer(OnPendingFlush, null, DebouncedFlushDelay, Timeout.InfiniteTimeSpan);
                }
            }

        }

        private void OnSingleBufferDelay(object? state)
        {
            List<(Tap, object)>? pendingTaps = null;
            lock (gate)
            {
                if (isBuffering && bufferCount == 1)
                    FlushCore(ref pendingTaps);
            }
            RunTaps(pendingTaps);
        }

        private void OnPendingFlush(object? state)
        {
            List<(Tap, object)>? pendingTaps = null;
            lock (gate)
            {
                flushPendingTimer = null;
                FlushCore(ref pendingTaps);
            }
            RunTaps(pendingTaps);
        }

        public Func<Task<R>> CreateBufferedFunction<R>(Func<Task<R>> work) => () => RunBuffered(work);

        public Func<A, Task<R>> CreateBufferedFunction<A, R>(Func<A, Task<R>> work) => a => RunBuffered(() => work(a));

        public Func<A, B, Task<R>> CreateBufferedFunction<A, B, R>(Func<A, B, Task<R>> work) => (a, b) => RunBuffered(() => work(a, b));

        public Func<A, B, C, Task<R>> CreateBufferedFunction<A, B, C, R>(Func<A, B, C, Task<R>> work) => (a, b, c) => RunBuffered(() => work(a, b, c));

        public Func<Task> CreateBufferedFunction(Func<Task> work) => () => RunBuffered(async () =>
        {
            await work().ConfigureAwait(false);
            return true;
        });

        public Func<A, Task> CreateBufferedFunction<A>(Func<A, Task> work) => a => RunBuffered(async () =>
        {
            await work(a).ConfigureAwait(false);
            return true;
        });

        // ---- idle / waiting -------------------------------------------------------------------------------------------------

        internal void AddInflight()
        {
            lock (idleLock)
            {
                if (inflight++ == 0)
                    idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        internal void ReleaseInflight()
        {
            TaskCompletionSource? done = null;
            lock (idleLock)
            {
                if (--inflight == 0)
                    done = idle;
            }
            done?.TrySetResult();
        }

        public Task WaitForIdleAsync(CancellationToken ct = default)
        {
            if (ReferenceEquals(currentHandlerOwner.Value, this))
                return Task.CompletedTask;

            Task pending;
            lock (idleLock)
            {
                pending = inflight == 0 ? Task.CompletedTask : idle.Task;
            }
            return pending.IsCompleted ? Task.CompletedTask : pending.WaitAsync(ct);
        }

        public async Task<T> WaitForEvent<T>(BaileysEvent<T> e, Func<T, bool>? predicate = null, TimeSpan? timeout = null, CancellationToken ct = default) where T : class
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = On(e, payload =>
            {
                try
                {
                    if (predicate == null || predicate(payload))
                        tcs.TrySetResult(payload);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            var task = tcs.Task;
            if (timeout.HasValue)
                task = task.WaitAsync(timeout.Value, time, ct);
            else
                task = task.WaitAsync(ct);
            return await task.ConfigureAwait(false);
        }

        // ---- lifecycle ------------------------------------------------------------------------------------------------------

        /// <summary>Stops accepting events and drops the buffer. Events already queued for subscribers are still delivered; handlers are not cancelled.</summary>
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                    return;
                disposed = true;
                bufferTimer?.Dispose();
                bufferTimer = null;
                flushPendingTimer?.Dispose();
                singleBufferTimer?.Dispose();
                singleBufferTimer = null;
                flushPendingTimer = null;
                isBuffering = false;
                bufferCount = 0;
                data = new BufferedEventData();
                historyCache.Clear();
            }
        }

        /// <summary>Like <see cref="Dispose"/>, then waits (up to 5 s) for the subscriptions to finish their queues and cancels the handlers that are still running.</summary>
        public async ValueTask DisposeAsync()
        {
            Dispose();
            try
            {
                await WaitForIdleAsync().WaitAsync(DrainTimeout, time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Logger.Warn("event handlers did not finish within the drain timeout, cancelling them");
            }
            handlerCts.Cancel();
        }

        // ---- legacy producer overloads: map the old (EmitType, payload) calls onto the new events ----------------------------

        internal void Emit(EmitType action, params ContactModel[] value)
        {
            switch (action)
            {
                case EmitType.Upsert:
                    Emit(BaileysEvents.ContactsUpsert, (IReadOnlyList<ContactModel>)value);
                    break;
                case EmitType.Update:
                    Emit(BaileysEvents.ContactsUpdate, (IReadOnlyList<ContactModel>)value);
                    break;
                default:
                    Logger.Trace($"contact {action} has no event");
                    break;
            }
        }

        internal void Emit(EmitType action, params NewsletterMetaData[] value)
        {
            var list = (IReadOnlyList<NewsletterMetaData>)value;
            switch (action)
            {
                case EmitType.Upsert:
                    Emit(BaileysEvents.NewsletterMetadataUpsert, list);
                    break;
                case EmitType.Update:
                    Emit(BaileysEvents.NewsletterMetadataUpdate, list);
                    break;
                case EmitType.Delete:
                    Emit(BaileysEvents.NewsletterMetadataDelete, list);
                    break;
            }
        }

        internal void Emit(EmitType action, MessageHistoryModel value)
        {
            if (action == EmitType.Set)
                Emit(BaileysEvents.MessagingHistorySet, value);
        }

        internal void Emit(EmitType action, ChatModel value)
        {
            switch (action)
            {
                case EmitType.Upsert:
                    Emit(BaileysEvents.ChatsUpsert, (IReadOnlyList<ChatModel>)new[] { value });
                    break;
                case EmitType.Update:
                    Emit(BaileysEvents.ChatsUpdate, (IReadOnlyList<ChatModel>)new[] { value });
                    break;
                case EmitType.Delete:
                    Emit(BaileysEvents.ChatsDelete, (IReadOnlyList<string>)new[] { value.ID });
                    break;
            }
        }

        internal void Emit(EmitType action, AuthenticationCreds creds)
        {
            if (action == EmitType.Update)
                Emit(BaileysEvents.CredsUpdate, new CredsUpdate(creds));
        }

        internal void Emit(EmitType action, MessageEventModel messageEvent)
        {
            switch (action)
            {
                case EmitType.Upsert:
                    Emit(BaileysEvents.MessagesUpsert, messageEvent);
                    break;
                case EmitType.Update:
                    Emit(BaileysEvents.MessagesUpdate, (IReadOnlyList<MessageUpdate>)messageEvent.Messages
                        .Select(m => new MessageUpdate { Key = m.Key, Update = new MessageUpdateModel { Key = m.Key }, Snapshot = m })
                        .ToList());
                    break;
                case EmitType.Delete:
                    Emit(BaileysEvents.MessagesDelete, (MessagesDelete)new MessagesDeleteKeys(messageEvent.Messages.Select(m => m.Key).ToList()));
                    break;
            }
        }

        internal void Emit(EmitType action, PresenceModel presenceModel)
        {
            if (action == EmitType.Update)
                Emit(BaileysEvents.PresenceUpdate, presenceModel);
        }

        public void Emit(EmitType action, params MessageReceipt[] messageReceipts)
        {
            if (action != EmitType.Update)
            {
                Logger.Trace($"message receipt {action} has no event");
                return;
            }

            var updates = messageReceipts.Select(r =>
            {
                var receipt = new UserReceipt { UserJid = r.RemoteJid };
                switch (r.Status)
                {
                    case WebMessageInfo.Types.Status.Read:
                        receipt.ReadTimestamp = r.Time;
                        break;
                    case WebMessageInfo.Types.Status.Played:
                        receipt.PlayedTimestamp = r.Time;
                        break;
                    default:
                        receipt.ReceiptTimestamp = r.Time;
                        break;
                }
                var key = new MessageKey { RemoteJid = r.RemoteJid, Id = r.MessageID, FromMe = true };
                return new MessageReceiptUpdate(key, receipt) { Status = r.Status };
            }).ToList();
            Emit(BaileysEvents.MessageReceiptUpdate, (IReadOnlyList<MessageReceiptUpdate>)updates);
        }

        internal void Emit(EmitType action, params MessageUpdate[] messageUpdates)
        {
            if (action == EmitType.Update)
                Emit(BaileysEvents.MessagesUpdate, (IReadOnlyList<MessageUpdate>)messageUpdates);
        }

        internal void Emit(EmitType action, MessageReactionModel messageReactionModel)
        {
            if (action == EmitType.Reaction)
                Emit(BaileysEvents.MessagesReaction, (IReadOnlyList<MessageReactionModel>)new[] { messageReactionModel });
        }

        internal void Emit(EmitType action, GroupParticipantUpdateModel groupParticipantUpdateModel)
        {
            if (action == EmitType.Update)
                Emit(BaileysEvents.GroupParticipantsUpdate, groupParticipantUpdateModel);
        }

        internal void Emit(EmitType action, GroupMetadataModel metadata)
        {
            switch (action)
            {
                case EmitType.Upsert:
                    Emit(BaileysEvents.GroupsUpsert, (IReadOnlyList<GroupMetadataModel>)new[] { metadata });
                    break;
                case EmitType.Update:
                    Emit(BaileysEvents.GroupsUpdate, (IReadOnlyList<GroupMetadataModel>)new[] { metadata });
                    break;
            }
        }

        internal void Emit(EmitType action, SyncState syncState)
        {
            if (action == EmitType.Update)
                Emit(BaileysEvents.SyncProgress, syncState);
        }

        // ---- subscriber -----------------------------------------------------------------------------------------------------

        private sealed class Subscriber
        {
            private readonly EventEmitter owner;
            private readonly BaileysEvent? filter;
            private readonly Func<EventBatch, CancellationToken, Task> handler;
            private readonly SubscriptionOptions options;
            private readonly System.Collections.Concurrent.ConcurrentQueue<EventBatch> queue = new();
            private int draining;
            private int queued;
            private int warned;
            private volatile bool disposed;

            public Subscriber(EventEmitter owner, BaileysEvent? filter, Func<EventBatch, CancellationToken, Task> handler, SubscriptionOptions options)
            {
                this.owner = owner;
                this.filter = filter;
                this.handler = handler;
                this.options = options;
            }

            public void Dispose() => disposed = true;

            /// <summary>Called under the emitter's lock: only queues and schedules, never runs handler code.</summary>
            public void Enqueue(EventBatch batch)
            {
                if (disposed || (filter != null && !batch.Has(filter)))
                    return;

                owner.AddInflight();
                queue.Enqueue(batch);
                if (Interlocked.Increment(ref queued) > options.QueueWarnThreshold && Interlocked.Exchange(ref warned, 1) == 0)
                    owner.Logger.Warn($"event subscription '{options.Name ?? filter?.Name ?? "process"}' has more than {options.QueueWarnThreshold} queued batches");

                Schedule();
            }

            private void Schedule()
            {
                if (Interlocked.CompareExchange(ref draining, 1, 0) == 0)
                    _ = Task.Run(DrainAsync);
            }

            private async Task DrainAsync()
            {
                try
                {
                    while (queue.TryDequeue(out var batch))
                    {
                        Interlocked.Decrement(ref queued);
                        try
                        {
                            if (!disposed)
                            {
                                currentHandlerOwner.Value = owner;
                                await handler(batch, owner.handlerCts.Token).ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex)
                        {
                            owner.ReportHandlerError(ex, options.Name ?? filter?.Name);
                        }
                        finally
                        {
                            owner.ReleaseInflight();
                        }
                    }
                }
                finally
                {
                    Volatile.Write(ref draining, 0);
                    if (!queue.IsEmpty)
                        Schedule();
                }
            }
        }
    }
}
