using System.Collections.Concurrent;
using System.Text.Json;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>The outcome of a pending ack: the server's ack stanza, or the error (connection closed) that ended the wait. Both null means it timed out.</summary>
    public sealed record PendingAckResult(BinaryNode? Ack, Exception? Error);

    /// <summary>
    /// A stanza sent and still waiting for its ack (Baileys <c>PendingNewsletterAck</c>). <see cref="Mutation"/> marks a channel edit or
    /// delete: it reuses the id of the post, so its ack only completes the mutation and is not a delivery ack of the post.
    /// </summary>
    public sealed class PendingMessageAck
    {
        private readonly TaskCompletionSource<PendingAckResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action<PendingMessageAck> _onFinished;

        internal PendingMessageAck(bool mutation, Action<PendingMessageAck> onFinished)
        {
            Mutation = mutation;
            _onFinished = onFinished;
        }

        public bool Mutation { get; }

        private int _waiters;

        /// <summary>Callers currently waiting for this ack. Retention does not end the entry while one is waiting.</summary>
        public int Waiters => Volatile.Read(ref _waiters);

        /// <summary>Retention ran out while someone was waiting; the last waiter to leave ends the entry.</summary>
        public bool Expired { get; internal set; }

        /// <summary>Cancels the retention timer (Baileys <c>cancelExpiry</c>).</summary>
        internal Action? CancelExpiry { get; set; }

        internal void AddWaiter() => Interlocked.Increment(ref _waiters);

        /// <summary>A waiter is done; the last one out ends an entry whose retention ran out meanwhile.</summary>
        internal void RemoveWaiter()
        {
            if (Interlocked.Decrement(ref _waiters) == 0 && Expired)
            {
                Finish();
            }
        }

        /// <summary>Retention ran out: ends the entry, or leaves that to the last waiter when one is still waiting for the ack.</summary>
        internal void Expire()
        {
            Expired = true;
            if (Waiters == 0)
            {
                Finish();
            }
        }

        public Task<PendingAckResult> Result => _result.Task;

        /// <summary>Completes the entry (first call wins) and removes it from the registry. A null <paramref name="ack"/> and <paramref name="error"/> means timed out.</summary>
        public void Finish(BinaryNode? ack = null, Exception? error = null)
        {
            if (_result.TrySetResult(new PendingAckResult(ack, error)))
            {
                _onFinished(this);
            }
        }
    }

    /// <summary>
    /// Baileys <c>pendingMessageAcks</c>: sent stanzas waiting for the server's <c>ack class="message"</c>, by <see cref="Key"/>
    /// (chat jid and message id; both channels and caller supplied ids can reuse an id across destinations). Thread-safe.
    /// </summary>
    public sealed class PendingMessageAcks
    {
        private readonly ConcurrentDictionary<string, PendingMessageAck> _entries = new(StringComparer.Ordinal);

        /// <summary>Baileys <c>messageAckKey</c>: a JSON array of the jid (normalised unless it is a newsletter) and the message id.</summary>
        public static string Key(string jid, string id)
            => JsonSerializer.Serialize(new[] { JidUtils.IsJidNewsletter(jid) ? jid : JidUtils.JidNormalizedUser(jid), id });

        public int Count => _entries.Count;

        public bool TryGet(string key, out PendingMessageAck entry) => _entries.TryGetValue(key, out entry!);

        /// <summary>Registers a pending ack; null when one is already registered for the key.</summary>
        public PendingMessageAck? Register(string key, bool mutation)
        {
            var entry = new PendingMessageAck(mutation, finished => _entries.TryRemove(new KeyValuePair<string, PendingMessageAck>(key, finished)));
            return _entries.TryAdd(key, entry) ? entry : null;
        }

        /// <summary>Ends every pending ack with <paramref name="error"/> (the connection closed).</summary>
        public void FinishAll(Exception error)
        {
            foreach (var entry in _entries.Values) entry.Finish(null, error);
        }
    }

    /// <summary>Baileys <c>newsletterServerIds</c>: the <c>server_id</c> of newsletter messages by ack key, bounded (1024) and evicting the oldest.</summary>
    public sealed class NewsletterServerIdCache
    {
        private const int Max = 1024;
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();

        public int Count { get { lock (_gate) return _values.Count; } }

        public void Set(string key, string serverId)
        {
            lock (_gate)
            {
                if (!_values.ContainsKey(key)) _order.Enqueue(key);
                _values[key] = serverId;
                while (_values.Count > Max && _order.TryDequeue(out var oldest)) _values.Remove(oldest);
                // deleted keys stay queued until evicted: rebuild when the queue outgrows the live entries
                if (_order.Count > Max * 2)
                {
                    var live = _order.Where(_values.ContainsKey).Distinct().ToList();
                    _order.Clear();
                    foreach (var k in live) _order.Enqueue(k);
                }
            }
        }

        public string? Get(string key)
        {
            lock (_gate) return _values.TryGetValue(key, out var value) ? value : null;
        }

        public void Delete(string key)
        {
            lock (_gate) _values.Remove(key);
        }

        public void Clear()
        {
            lock (_gate) { _values.Clear(); _order.Clear(); }
        }
    }
}
