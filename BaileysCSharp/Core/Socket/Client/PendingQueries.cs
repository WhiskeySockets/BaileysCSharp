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

        public int Count => _pending.Count;

        public static Boom ClosedError() => new("Connection Closed", new BoomData(428));

        public static Boom TimeoutError() => new("Timed Out", new BoomData(408));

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
                throw new InvalidOperationException($"A query with id '{id}' is already pending");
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
                    throw TimeoutError();
                }
            }
            finally
            {
                _pending.TryRemove(new KeyValuePair<string, TaskCompletionSource<BinaryNode>>(id, tcs));
            }
        }

        /// <summary>Completes the query whose id matches the response. Called inline by the reader loop.</summary>
        public bool TryComplete(BinaryNode response)
        {
            if (response.attrs == null || !response.attrs.TryGetValue("id", out var id)) return false;
            return _pending.TryRemove(id, out var tcs) && tcs.TrySetResult(response);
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
