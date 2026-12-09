using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Offline catch-up loop (Baileys <c>socket.ts</c>: <c>requestOfflineBatch</c>, <c>noteOfflineStanza</c>, <c>stopOfflineCatchUp</c>).
    /// The server delivers the offline backlog one batch per <c>ib/offline_batch</c> request and holds the rest, live stanzas included, until it is
    /// asked again. WA Web (WAWebOfflineHandler) asks for the next batch as soon as the previous one has arrived, so after the
    /// <c>offline_preview</c> this keeps asking whenever the stanzas flagged <c>offline</c> stop arriving for <see cref="DebounceMs"/>,
    /// until the <c>offline</c> end marker comes (<see cref="Stop"/>). A failed request is retried after the same delay while the catch-up is active.
    /// </summary>
    internal sealed class OfflineBatchRequester
    {
        /// <summary>Stanzas asked for in each <c>offline_batch</c> request (Baileys <c>OFFLINE_BATCH_SIZE</c>).</summary>
        public const int BatchSize = 100;
        /// <summary>Quiet time after the last offline stanza before the next batch is requested (Baileys <c>OFFLINE_BATCH_DEBOUNCE_MS</c>).</summary>
        public const int DebounceMs = 100;

        private readonly Func<BinaryNode, Task> send;
        private readonly Func<bool> isOpen;
        private readonly TimeProvider time;
        private readonly ILogger logger;
        private readonly object gate = new();
        private bool active;
        private int stanzasSinceRequest;
        private ITimer? timer;
        private long generation;

        public OfflineBatchRequester(Func<BinaryNode, Task> send, Func<bool> isOpen, TimeProvider time, ILogger logger)
        {
            this.send = send;
            this.isOpen = isOpen;
            this.time = time;
            this.logger = logger;
        }

        public static BinaryNode BuildRequestNode() => new("ib")
        {
            content = new[] { new BinaryNode("offline_batch") { attrs = new Dictionary<string, string> { { "count", BatchSize.ToString() } } } }
        };

        /// <summary>True between <see cref="StartAsync"/> and <see cref="Stop"/>.</summary>
        public bool IsActive
        {
            get { lock (gate) return active; }
        }

        /// <summary>The <c>offline_preview</c> arrived: starts the catch-up and requests the first batch.</summary>
        public Task StartAsync()
        {
            lock (gate)
            {
                StopLocked();
                active = true;
            }
            return RequestAsync();
        }

        /// <summary>The <c>offline</c> end marker arrived, or the connection ended.</summary>
        public void Stop()
        {
            lock (gate) StopLocked();
        }

        private void StopLocked()
        {
            active = false;
            stanzasSinceRequest = 0;
            ClearTimerLocked();
        }

        private void ClearTimerLocked()
        {
            generation++;
            timer?.Dispose();
            timer = null;
        }

        /// <summary>Counts a stanza of the offline catch-up (it carries the <c>offline</c> attribute) and asks for the next batch once the current one stops arriving.</summary>
        public void NoteStanza(BinaryNode frame)
        {
            if (frame.attrs == null || !frame.attrs.ContainsKey("offline"))
            {
                return;
            }

            lock (gate)
            {
                if (!active)
                {
                    return;
                }

                stanzasSinceRequest++;
                ClearTimerLocked();
                var expected = generation;
                timer = DetachedTask.CreateTimer(time, _ => OnQuiet(expected), TimeSpan.FromMilliseconds(DebounceMs));
            }
        }

        private void OnQuiet(long expected)
        {
            int received;
            lock (gate)
            {
                if (expected != generation || !active || stanzasSinceRequest == 0)
                {
                    return;
                }
                timer = null;
                received = stanzasSinceRequest;
            }

            logger.Debug(new { received }, "requesting next offline batch");
            _ = RequestAsync();
        }

        private async Task RequestAsync()
        {
            lock (gate) stanzasSinceRequest = 0;
            try
            {
                await send(BuildRequestNode()).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.Warn(new { ex.Message }, "failed to request offline batch");
                // the server holds everything after the current batch until it is asked again, so a lost request would stall the
                // catch-up while the socket stays open
                lock (gate)
                {
                    if (active && isOpen())
                    {
                        ClearTimerLocked();
                        var expected = generation;
                        timer = DetachedTask.CreateTimer(time, _ => OnRetry(expected), TimeSpan.FromMilliseconds(DebounceMs));
                    }
                }
            }
        }

        private void OnRetry(long expected)
        {
            lock (gate)
            {
                if (expected != generation || !active)
                {
                    return;
                }
                timer = null;
            }
            _ = RequestAsync();
        }
    }
}
