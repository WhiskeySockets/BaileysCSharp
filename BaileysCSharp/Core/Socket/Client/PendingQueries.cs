using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.WABinary;
using System.Collections.Concurrent;

namespace BaileysCSharp.Core.Socket.Client
{
    /// <summary>
    /// Correlates iq queries with their responses by id (Baileys <c>waitForMessage</c> + <c>query</c>).
    /// Every query has a timeout, is removed on completion, and all pending queries fail when the connection closes.
    /// </summary>
    internal sealed class PendingQueries
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<BinaryNode>> _pending = new();
        private volatile Exception? _closedReason;
        private readonly Action<string>? _onDuplicateResponse;

        /// <param name="onDuplicateResponse">Called with the id when a second response arrives for a query that already got its response (the later one is dropped).</param>
        public PendingQueries(Action<string>? onDuplicateResponse = null)
        {
            _onDuplicateResponse = onDuplicateResponse;
        }

        public int Count => _pending.Count;

        public static Boom ClosedError() => new("Connection Closed", new BoomData(428));

        public static Boom TimeoutError() => new("Timed Out", new BoomData(408));

        /// <summary>A query with the same id is still waiting for its response (Baileys <c>waitForMessage</c>: Boom 409).</summary>
        public static Boom DuplicateTagError(string id) => new("duplicate in-flight query tag", new BoomData(409, new Dictionary<string, string> { ["msgId"] = id }));

        /// <summary>Re-opens the correlator for a new connection (the socket instance can be reconnected).</summary>
        public void Open() => _closedReason = null;

        /// <summary>
        /// Registers the query BEFORE sending (so a fast response cannot be missed), sends it, then waits for the response.
        /// </summary>
        public async Task<BinaryNode> QueryAsync(string id, Func<Task> send, TimeSpan timeout, TimeProvider timeProvider, CancellationToken ct = default)
        {
            ThrowIfClosed();

            var tcs = new TaskCompletionSource<BinaryNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pending.TryAdd(id, tcs))
            {
                throw DuplicateTagError(id);
            }

            try
            {
                // FailAll may have run between the check above and TryAdd
                if (_closedReason is { } reason)
                {
                    tcs.TrySetException(reason);
                }

                await send().ConfigureAwait(false);

                if (timeout <= TimeSpan.Zero) timeout = Timeout.InfiniteTimeSpan;
                try
                {
                    return await tcs.Task.WaitAsync(timeout, timeProvider, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    throw new Boom($"Timed out waiting for response to query {id}", new BoomData(408, new Dictionary<string, string>
                    {
                        ["msgId"] = id,
                        ["timeoutMs"] = ((long)timeout.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    }));
                }
            }
            finally
            {
                _pending.TryRemove(new KeyValuePair<string, TaskCompletionSource<BinaryNode>>(id, tcs));
            }
        }

        /// <summary>
        /// Completes the query whose id matches the response. Called inline by the reader loop. The entry stays registered until the query
        /// finishes, so a second response for the same id is recognised, reported through the duplicate callback and dropped.
        /// </summary>
        public bool TryComplete(BinaryNode response)
        {
            if (response.attrs == null || !response.attrs.TryGetValue("id", out var id)) return false;
            if (!_pending.TryGetValue(id, out var tcs)) return false;
            if (tcs.TrySetResult(response)) return true;

            _onDuplicateResponse?.Invoke(id);
            return false;
        }

        /// <summary>Fails every pending query and rejects new ones until <see cref="Open"/>.</summary>
        public void FailAll(Exception? reason = null)
        {
            reason ??= ClosedError();
            _closedReason = reason;
            foreach (var key in _pending.Keys)
            {
                if (_pending.TryRemove(key, out var tcs))
                {
                    tcs.TrySetException(reason);
                }
            }
        }

        private void ThrowIfClosed()
        {
            if (_closedReason != null) throw ClosedError();
        }
    }
}
