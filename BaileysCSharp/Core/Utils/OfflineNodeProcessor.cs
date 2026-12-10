using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Stanza types handled by the <see cref="OfflineNodeProcessor"/> (Baileys <c>MessageType</c>).</summary>
    public static class OfflineNodeTypes
    {
        public const string Message = "message";
        public const string Status = "status";
        public const string Call = "call";
        public const string Receipt = "receipt";
        public const string Notification = "notification";
    }

    /// <summary>
    /// Port of Baileys <c>makeOfflineNodeProcessor</c>: stanzas flagged <c>offline</c> are queued and processed strictly one at a time in
    /// arrival order on a background loop, yielding after every batch. <see cref="Enqueue"/> never blocks, so the reader loop and the
    /// ordered dispatcher keep running while a backlog is worked off. Handler errors are reported and do not stop the loop.
    /// </summary>
    public sealed class OfflineNodeProcessor
    {
        private readonly IReadOnlyDictionary<string, Func<BinaryNode, Task>> _handlers;
        private readonly Func<bool> _isOpen;
        private readonly Action<Exception, string> _onUnexpectedError;
        private readonly Func<Task> _yield;
        private readonly int _batchSize;

        private readonly object _gate = new();
        private readonly Queue<(string Type, BinaryNode Node)> _nodes = new();
        private Task _loop = Task.CompletedTask;
        private bool _processing;

        public OfflineNodeProcessor(
            IReadOnlyDictionary<string, Func<BinaryNode, Task>> handlers,
            Func<bool> isOpen,
            Action<Exception, string> onUnexpectedError,
            Func<Task>? yieldToScheduler = null,
            int batchSize = 10)
        {
            _handlers = handlers;
            _isOpen = isOpen;
            _onUnexpectedError = onUnexpectedError;
            _yield = yieldToScheduler ?? YieldAsync;
            _batchSize = Math.Max(1, batchSize);
        }

        private static async Task YieldAsync() => await Task.Yield();

        /// <summary>Number of queued, not yet started nodes.</summary>
        public int Pending { get { lock (_gate) return _nodes.Count; } }

        public void Enqueue(string type, BinaryNode node)
        {
            lock (_gate)
            {
                _nodes.Enqueue((type, node));
                if (_processing)
                {
                    return;
                }
                _processing = true;
                _loop = Task.Run(RunAsync);
            }
        }

        /// <summary>Completes when the queue is empty and no node is being processed.</summary>
        public Task WaitForIdleAsync()
        {
            lock (_gate) return _processing ? _loop : Task.CompletedTask;
        }

        private async Task RunAsync()
        {
            var processedInBatch = 0;
            try
            {
                while (true)
                {
                    (string Type, BinaryNode Node) item;
                    lock (_gate)
                    {
                        if (_nodes.Count == 0 || !_isOpen())
                        {
                            // a closed connection never resumes: drop what is left
                            _nodes.Clear();
                            _processing = false;
                            return;
                        }
                        item = _nodes.Dequeue();
                    }

                    if (!_handlers.TryGetValue(item.Type, out var handler))
                    {
                        _onUnexpectedError(new InvalidOperationException($"unknown offline node type: {item.Type}"), "processing offline node");
                        continue;
                    }

                    try
                    {
                        await handler(item.Node).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _onUnexpectedError(ex, $"processing offline {item.Type}");
                    }

                    // give other work a turn after a batch so a large backlog does not monopolise a thread
                    if (++processedInBatch >= _batchSize)
                    {
                        processedInBatch = 0;
                        await _yield().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _processing = false;
                    _nodes.Clear();
                }
                _onUnexpectedError(ex, "processing offline nodes");
            }
        }
    }
}
