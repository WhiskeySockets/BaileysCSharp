namespace BaileysCSharp.Core.Events.Stores
{
    /// <summary>
    /// Base of the legacy per-type stores (<c>socket.EV.Message</c>, ...): thin adapters over <see cref="EventEmitter"/>. They subscribe to the
    /// emitter when the first handler is added and invoke their .NET event handlers one by one (a throwing handler is logged and does not stop the others).
    /// Handlers run on the subscription's worker, outside any lock, after consolidation: <c>Flush()</c> delivers one callback per flush, not per emit.
    /// </summary>
    public abstract class LegacyEventStore
    {
        private readonly EventEmitter owner;
        private readonly object subscribeLock = new();
        private IDisposable? subscription;

        internal LegacyEventStore(EventEmitter owner)
        {
            this.owner = owner;
        }

        /// <summary>Called by the event accessors: starts receiving events from the emitter (once).</summary>
        protected void EnsureSubscribed()
        {
            lock (subscribeLock)
            {
                subscription ??= owner.Process(batch =>
                {
                    Handle(batch);
                });
            }
        }

        protected abstract void Handle(EventBatch batch);

        protected void Raise<T>(EventHandler<T>? handlers, T args)
        {
            if (handlers == null)
                return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try
                {
                    ((EventHandler<T>)handler)(this, args);
                }
                catch (Exception ex)
                {
                    owner.ReportHandlerError(ex, GetType().Name);
                }
            }
        }
    }
}
