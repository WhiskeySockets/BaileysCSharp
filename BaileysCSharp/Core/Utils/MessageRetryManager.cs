using BaileysCSharp.Core.Logging;
using Proto;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Retry reason codes matching WhatsApp Web's Signal error codes (Baileys <c>RetryReason</c>).</summary>
    public enum RetryReason
    {
        UnknownError = 0,
        SignalErrorNoSession = 1,
        SignalErrorInvalidKey = 2,
        SignalErrorInvalidKeyId = 3,
        /// <summary>MAC verification failed: the most common cause of decryption failures.</summary>
        SignalErrorInvalidMessage = 4,
        SignalErrorInvalidSignature = 5,
        SignalErrorFutureMessage = 6,
        /// <summary>Explicit MAC failure: the session is definitely out of sync.</summary>
        SignalErrorBadMac = 7,
        SignalErrorInvalidSession = 8,
        SignalErrorInvalidMsgKey = 9,
        BadBroadcastEphemeralSetting = 10,
        UnknownCompanionNoPrekey = 11,
        AdvFailure = 12,
        StatusRevokeDelay = 13,
    }

    public sealed class RetryStatistics
    {
        public int TotalRetries { get; set; }
        public int SuccessfulRetries { get; set; }
        public int FailedRetries { get; set; }
        public int MediaRetries { get; set; }
        public int SessionRecreations { get; set; }
        public int PhoneRequests { get; set; }
    }

    /// <summary>A cached sent message; <see cref="GroupStatus"/> is set for a message sent as a group status, so its retry resend is flagged again.</summary>
    public sealed record RecentMessage(Message Message, long Timestamp, bool GroupStatus = false);

    public readonly record struct SessionRecreateDecision(bool Recreate, string Reason);

    /// <summary>
    /// Baileys <c>msgRetryCounterCache</c>: where the retry counters of messages (message id, and <c>id:participant</c> for re-sends) are kept.
    /// Supply one through <see cref="Types.SocketConfig.MsgRetryCounterCache"/> to share counters (for example across instances); expiry is up to the implementation.
    /// </summary>
    public interface IMsgRetryCounterCache
    {
        bool TryGet(string key, out int value);
        void Set(string key, int value);
        void Remove(string key);
    }

    /// <summary>
    /// Port of Baileys <c>MessageRetryManager</c>: a bounded recent-sent-messages cache (so retry receipts can be answered without the
    /// application's <c>getMessage</c>), per-message retry counters, MAC-error aware session recreation decisions, base-key dedupe and
    /// delayed phone (placeholder resend) requests. Thread-safe; all time comes from a <see cref="TimeProvider"/>.
    /// </summary>
    public sealed class MessageRetryManager : IDisposable
    {
        /// <summary>Counter store used by the retry manager: a LRU/TTL cache by default, or the application's <c>MsgRetryCounterCache</c>.</summary>
        private interface ICounterStore
        {
            bool TryGet(string key, out int value);
            void Set(string key, int value);
            void Remove(string key);
            void Clear();
        }

        private sealed class LruCounterStore(LruTtlCache<string, int> cache) : ICounterStore
        {
            public bool TryGet(string key, out int value) => cache.TryGet(key, out value);
            public void Set(string key, int value) => cache.Set(key, value);
            public void Remove(string key) => cache.Remove(key);
            public void Clear() => cache.Clear();
        }

        private sealed class ExternalCounterStore(IMsgRetryCounterCache cache) : ICounterStore
        {
            public bool TryGet(string key, out int value) => cache.TryGet(key, out value);
            public void Set(string key, int value) => cache.Set(key, value);
            public void Remove(string key) => cache.Remove(key);
            public void Clear() { } // owned by the application
        }

        /// <summary>Number of sent messages cached for handling retry receipts.</summary>
        public const int RecentMessagesSize = 512;
        public static readonly TimeSpan RecentMessagesTtl = TimeSpan.FromMinutes(5);
        /// <summary>Baileys <c>groupStatusIds</c>: size and TTL of the group status memory.</summary>
        public const int GroupStatusIdsSize = 1024;
        public static readonly TimeSpan GroupStatusIdsTtl = TimeSpan.FromMinutes(15);
        /// <summary>Minimum time between non-MAC session recreations of one jid.</summary>
        public static readonly TimeSpan RecreateSessionTimeout = TimeSpan.FromHours(1);
        public static readonly TimeSpan RetryCounterTtl = TimeSpan.FromMinutes(15);
        /// <summary>Lifetime of the per-(message, device) resend counters (Baileys msgRetryCounterCache, 1 hour).</summary>
        public static readonly TimeSpan ResendCounterTtl = TimeSpan.FromHours(1);
        public static readonly TimeSpan PhoneRequestDelay = TimeSpan.FromMilliseconds(3000);
        // bound for the caches that are unbounded in Baileys (TTL only)
        private const int CounterCacheSize = 10_000;
        private const int BaseKeyCacheSize = 1024;
        private const char MessageKeySeparator = '\0';

        private readonly object _gate = new();
        private readonly ILogger _logger;
        private readonly TimeProvider _time;
        private int _maxMsgRetryCount;

        private readonly LruTtlCache<string, RecentMessage> _recentMessages;
        // chat and message ids of messages sent as a group status. Kept apart from the recent messages because that entry can be dropped while
        // other recipient devices may still ask for a resend that must carry is_group_status again
        private readonly LruTtlCache<string, bool> _groupStatusIds;
        private readonly Dictionary<string, string> _messageKeyIndex = new(StringComparer.Ordinal);
        private readonly LruTtlCache<string, long> _sessionRecreateHistory;
        private readonly ICounterStore _retryCounters;
        private readonly ICounterStore _resendCounters;
        private readonly LruTtlCache<string, byte[]> _baseKeys;
        private readonly Dictionary<string, ITimer> _pendingPhoneRequests = new(StringComparer.Ordinal);
        private readonly RetryStatistics _statistics = new();
        private bool _disposed;

        public MessageRetryManager(ILogger logger, int maxMsgRetryCount, TimeProvider? timeProvider = null, int recentMessagesSize = RecentMessagesSize, IMsgRetryCounterCache? counterCache = null)
        {
            _logger = logger;
            _maxMsgRetryCount = maxMsgRetryCount;
            _time = timeProvider ?? TimeProvider.System;

            _recentMessages = new LruTtlCache<string, RecentMessage>(recentMessagesSize, RecentMessagesTtl, _time, updateAgeOnGet: false, onRemoved: OnRecentMessageRemoved);
            _groupStatusIds = new LruTtlCache<string, bool>(GroupStatusIdsSize, GroupStatusIdsTtl, _time, updateAgeOnGet: false);
            _sessionRecreateHistory = new LruTtlCache<string, long>(CounterCacheSize, RecreateSessionTimeout * 2, _time, false);
            _retryCounters = counterCache != null ? new ExternalCounterStore(counterCache) : new LruCounterStore(new LruTtlCache<string, int>(CounterCacheSize, RetryCounterTtl, _time, updateAgeOnGet: true));
            _baseKeys = new LruTtlCache<string, byte[]>(BaseKeyCacheSize, RetryCounterTtl, _time, false);
            _resendCounters = counterCache != null ? new ExternalCounterStore(counterCache) : new LruCounterStore(new LruTtlCache<string, int>(CounterCacheSize, ResendCounterTtl, _time, false));
        }

        public int MaxMsgRetryCount { get => Volatile.Read(ref _maxMsgRetryCount); set => Volatile.Write(ref _maxMsgRetryCount, value); }

        /// <summary>A snapshot of the retry statistics.</summary>
        public RetryStatistics Statistics
        {
            get
            {
                lock (_gate)
                {
                    return new RetryStatistics
                    {
                        TotalRetries = _statistics.TotalRetries,
                        SuccessfulRetries = _statistics.SuccessfulRetries,
                        FailedRetries = _statistics.FailedRetries,
                        MediaRetries = _statistics.MediaRetries,
                        SessionRecreations = _statistics.SessionRecreations,
                        PhoneRequests = _statistics.PhoneRequests,
                    };
                }
            }
        }

        /// <summary>Number of cached recent messages (expired entries are dropped first).</summary>
        public int RecentMessageCount { get { lock (_gate) return _recentMessages.Count; } }

        private static string KeyToString(string to, string id) => $"{to}{MessageKeySeparator}{id}";

        private void OnRecentMessageRemoved(string key, RecentMessage _)
        {
            // called under _gate
            var index = key.LastIndexOf(MessageKeySeparator);
            if (index > -1)
            {
                var messageId = key[(index + 1)..];
                if (_messageKeyIndex.TryGetValue(messageId, out var current) && current == key)
                {
                    _messageKeyIndex.Remove(messageId);
                }
            }
        }

        /// <summary>Adds a sent/received message to the cache for retry handling.</summary>
        public void AddRecentMessage(string to, string id, Message message, bool groupStatus = false)
        {
            lock (_gate)
            {
                var key = KeyToString(to, id);
                _recentMessages.Set(key, new RecentMessage(message, _time.GetUtcNow().ToUnixTimeMilliseconds(), groupStatus));
                _messageKeyIndex[id] = key;
                if (groupStatus)
                {
                    _groupStatusIds.Set(key, true);
                }
            }
            _logger.Debug($"Added message to retry cache: {to}/{id}");
        }

        /// <summary>Baileys <c>isGroupStatusMessage</c>: true when the message was sent as a group status, even after its cache entry was removed.</summary>
        public bool IsGroupStatusMessage(string to, string id)
        {
            lock (_gate)
            {
                return _groupStatusIds.TryGet(KeyToString(to, id), out _);
            }
        }

        public RecentMessage? GetRecentMessage(string to, string id)
        {
            lock (_gate)
            {
                return _recentMessages.TryGet(KeyToString(to, id), out var message) ? message : null;
            }
        }

        /// <summary>
        /// Whether the session with <paramref name="jid"/> should be recreated: always without a session, immediately for MAC errors
        /// (codes 4 and 7), otherwise when the last recreation is over an hour ago.
        /// </summary>
        public SessionRecreateDecision ShouldRecreateSession(string jid, bool hasSession, RetryReason? errorCode = null)
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow().ToUnixTimeMilliseconds();

                if (!hasSession)
                {
                    _sessionRecreateHistory.Set(jid, now);
                    _statistics.SessionRecreations++;
                    return new SessionRecreateDecision(true, "we don't have a Signal session with them");
                }

                if (IsMacError(errorCode))
                {
                    _sessionRecreateHistory.Set(jid, now);
                    _statistics.SessionRecreations++;
                    _logger.Warn(new { jid, errorCode = errorCode.ToString() }, "MAC error detected, forcing immediate session recreation");
                    return new SessionRecreateDecision(true, $"MAC error (code {(int)errorCode!.Value}: {errorCode}), immediate session recreation");
                }

                if (!_sessionRecreateHistory.TryGet(jid, out var prev) || now - prev > (long)RecreateSessionTimeout.TotalMilliseconds)
                {
                    _sessionRecreateHistory.Set(jid, now);
                    _statistics.SessionRecreations++;
                    return new SessionRecreateDecision(true, "retry count > 1 and over an hour since last recreation");
                }

                return new SessionRecreateDecision(false, "");
            }
        }

        /// <summary>Parses the <c>error</c> attribute of a retry node; null when absent or not a number, unknown codes map to UnknownError.</summary>
        public static RetryReason? ParseRetryErrorCode(string? errorAttr)
        {
            if (string.IsNullOrEmpty(errorAttr) || !int.TryParse(errorAttr, out var code))
            {
                return null;
            }
            return code >= (int)RetryReason.UnknownError && code <= (int)RetryReason.StatusRevokeDelay
                ? (RetryReason)code
                : RetryReason.UnknownError;
        }

        public static bool IsMacError(RetryReason? errorCode)
            => errorCode is RetryReason.SignalErrorInvalidMessage or RetryReason.SignalErrorBadMac;

        /// <summary>Increments and returns the retry counter of a message.</summary>
        public int IncrementRetryCount(string messageId)
        {
            lock (_gate)
            {
                _retryCounters.TryGet(messageId, out var current);
                _retryCounters.Set(messageId, current + 1);
                _statistics.TotalRetries++;
                return current + 1;
            }
        }

        /// <summary>
        /// Baileys <c>tryIncrement</c> (M12): checks the limit and increments in one critical section, so two parallel retry requests for a
        /// message cannot both pass the check. <c>Proceed</c> is false (counter untouched, <c>Count</c> is the current value) once the maximum
        /// was reached; otherwise the counter was incremented and <c>Count</c> is the new value. Prefer it over
        /// <see cref="HasExceededMaxRetries"/> followed by <see cref="IncrementRetryCount"/>.
        /// </summary>
        public (bool Proceed, int Count) TryIncrement(string messageId)
        {
            lock (_gate)
            {
                _retryCounters.TryGet(messageId, out var current);
                if (current >= MaxMsgRetryCount)
                {
                    return (false, current);
                }

                _retryCounters.Set(messageId, current + 1);
                _statistics.TotalRetries++;
                return (true, current + 1);
            }
        }

        public int GetRetryCount(string messageId)
        {
            lock (_gate)
            {
                return _retryCounters.TryGet(messageId, out var count) ? count : 0;
            }
        }

        /// <summary>Baileys <c>willSendMessageAgain</c>: whether a message was re-sent to <paramref name="participant"/> fewer than the maximum number of times.</summary>
        public bool WillSendMessageAgain(string id, string participant)
        {
            lock (_gate)
            {
                return (_resendCounters.TryGet($"{id}:{participant}", out var count) ? count : 0) < MaxMsgRetryCount;
            }
        }

        /// <summary>Baileys <c>updateSendMessageAgainCount</c>.</summary>
        public void UpdateSendMessageAgainCount(string id, string participant)
        {
            lock (_gate)
            {
                var key = $"{id}:{participant}";
                _resendCounters.TryGet(key, out var count);
                _resendCounters.Set(key, count + 1);
            }
        }

        /// <summary>
        /// Baileys <c>msgRetryCache</c> key of a message's retry requests: <c>{id}:{participant}</c> where the participant falls back to the
        /// chat, then to the stanza's <c>from</c> (never the literal "undefined", which would merge every participant-less stanza).
        /// </summary>
        public static string RetryCacheKey(string messageId, string? participant, string? remoteJid, string? from)
            => $"{messageId}:{(!string.IsNullOrEmpty(participant) ? participant : !string.IsNullOrEmpty(remoteJid) ? remoteJid : from)}";

        /// <summary>Records the number of retry requests sent for a <see cref="RetryCacheKey"/> (shares the store of the re-send counters, like Baileys' one <c>msgRetryCache</c>).</summary>
        public void SetRetryRequestCount(string cacheKey, int count)
        {
            lock (_gate) _resendCounters.Set(cacheKey, count);
        }

        /// <summary>The number recorded by <see cref="SetRetryRequestCount"/> (or the re-send counter) for the key, 0 when none.</summary>
        public int GetRetryRequestCount(string cacheKey)
        {
            lock (_gate) return _resendCounters.TryGet(cacheKey, out var count) ? count : 0;
        }

        public bool HasExceededMaxRetries(string messageId) => GetRetryCount(messageId) >= MaxMsgRetryCount;

        public void MarkRetrySuccess(string messageId)
        {
            lock (_gate)
            {
                _statistics.SuccessfulRetries++;
                CleanupLocked(messageId);
            }
        }

        public void MarkRetryFailed(string messageId)
        {
            lock (_gate)
            {
                _statistics.FailedRetries++;
                CleanupLocked(messageId);
            }
        }

        private void CleanupLocked(string messageId)
        {
            _retryCounters.Remove(messageId);
            CancelPendingPhoneRequestLocked(messageId);
            if (_messageKeyIndex.TryGetValue(messageId, out var key))
            {
                _recentMessages.Remove(key);
                _messageKeyIndex.Remove(messageId);
            }
        }

        /// <summary>
        /// Schedules <paramref name="callback"/> after <paramref name="delay"/> (default 3 s), replacing a request already pending for
        /// the message. A failing callback is logged. Cancelled by <see cref="CancelPendingPhoneRequest"/>, mark success/failed and <see cref="Clear"/>.
        /// </summary>
        public void SchedulePhoneRequest(string messageId, Func<Task> callback, TimeSpan? delay = null)
        {
            var wait = delay ?? PhoneRequestDelay;
            lock (_gate)
            {
                if (_disposed) return;
                CancelPendingPhoneRequestLocked(messageId);

                ITimer? timer = null;
                // the timer must not carry the caller's AsyncLocal key-store transaction into the callback
                timer = DetachedTask.CreateTimer(_time, _ =>
                {
                    lock (_gate)
                    {
                        // a replaced/cancelled request must not fire
                        if (!_pendingPhoneRequests.TryGetValue(messageId, out var current) || !ReferenceEquals(current, timer)) return;
                        _pendingPhoneRequests.Remove(messageId);
                        _statistics.PhoneRequests++;
                    }
                    timer?.Dispose();
                    _ = RunPhoneRequestAsync(messageId, callback);
                }, wait);
                _pendingPhoneRequests[messageId] = timer;
            }
            _logger.Debug($"Scheduled phone request for message {messageId} with {(int)wait.TotalMilliseconds}ms delay");
        }

        private async Task RunPhoneRequestAsync(string messageId, Func<Task> callback)
        {
            try
            {
                await callback().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warn(new { ex.Message, messageId }, "failed to send scheduled phone request");
            }
        }

        public bool HasPendingPhoneRequest(string messageId)
        {
            lock (_gate) return _pendingPhoneRequests.ContainsKey(messageId);
        }

        public void CancelPendingPhoneRequest(string messageId)
        {
            bool cancelled;
            lock (_gate)
            {
                cancelled = CancelPendingPhoneRequestLocked(messageId);
            }
            if (cancelled)
            {
                _logger.Debug($"Cancelled pending phone request for message {messageId}");
            }
        }

        private bool CancelPendingPhoneRequestLocked(string messageId)
        {
            if (_pendingPhoneRequests.Remove(messageId, out var timer))
            {
                timer.Dispose();
                return true;
            }
            return false;
        }

        public void Clear()
        {
            lock (_gate)
            {
                _recentMessages.Clear();
                _groupStatusIds.Clear();
                _messageKeyIndex.Clear();
                _sessionRecreateHistory.Clear();
                _retryCounters.Clear();
                _resendCounters.Clear();
                _baseKeys.Clear();
                foreach (var timer in _pendingPhoneRequests.Values) timer.Dispose();
                _pendingPhoneRequests.Clear();
                _statistics.TotalRetries = _statistics.SuccessfulRetries = _statistics.FailedRetries = 0;
                _statistics.MediaRetries = _statistics.SessionRecreations = _statistics.PhoneRequests = 0;
            }
        }

        public void SaveBaseKey(string addr, string msgId, byte[] baseKey)
        {
            lock (_gate) _baseKeys.Set($"{addr}:{msgId}", baseKey);
        }

        public bool HasSameBaseKey(string addr, string msgId, byte[] baseKey)
        {
            lock (_gate)
            {
                return _baseKeys.TryGet($"{addr}:{msgId}", out var stored) && stored.AsSpan().SequenceEqual(baseKey);
            }
        }

        public void DeleteBaseKey(string addr, string msgId)
        {
            lock (_gate) _baseKeys.Remove($"{addr}:{msgId}");
        }

        public void Dispose()
        {
            lock (_gate) _disposed = true;
            Clear();
        }

        /// <summary>Size-bounded LRU with an absolute/sliding TTL on a <see cref="TimeProvider"/>. Not thread-safe (callers lock).</summary>
        private sealed class LruTtlCache<TKey, TValue> where TKey : notnull
        {
            private sealed class Entry
            {
                public required TKey Key;
                public required TValue Value;
                public DateTimeOffset Expires;
            }

            private readonly Dictionary<TKey, LinkedListNode<Entry>> _map = new();
            private readonly LinkedList<Entry> _order = new(); // first = most recently used
            private readonly int _max;
            private readonly TimeSpan _ttl;
            private readonly TimeProvider _time;
            private readonly bool _updateAgeOnGet;
            private readonly Action<TKey, TValue>? _onRemoved;

            public LruTtlCache(int max, TimeSpan ttl, TimeProvider time, bool updateAgeOnGet, Action<TKey, TValue>? onRemoved = null)
            {
                _max = max;
                _ttl = ttl;
                _time = time;
                _updateAgeOnGet = updateAgeOnGet;
                _onRemoved = onRemoved;
            }

            public int Count
            {
                get { PurgeExpired(); return _map.Count; }
            }

            public bool TryGet(TKey key, out TValue value)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    var now = _time.GetUtcNow();
                    if (node.Value.Expires > now)
                    {
                        if (_updateAgeOnGet) node.Value.Expires = now + _ttl;
                        _order.Remove(node);
                        _order.AddFirst(node);
                        value = node.Value.Value;
                        return true;
                    }
                    RemoveNode(node);
                }
                value = default!;
                return false;
            }

            public void Set(TKey key, TValue value)
            {
                PurgeExpired();
                if (_map.TryGetValue(key, out var existing))
                {
                    _order.Remove(existing);
                    _map.Remove(key);
                }
                var node = _order.AddFirst(new Entry { Key = key, Value = value, Expires = _time.GetUtcNow() + _ttl });
                _map[key] = node;
                while (_map.Count > _max && _order.Last != null)
                {
                    RemoveNode(_order.Last);
                }
            }

            public void Remove(TKey key)
            {
                if (_map.TryGetValue(key, out var node)) RemoveNode(node);
            }

            public void Clear()
            {
                _map.Clear();
                _order.Clear();
            }

            private void RemoveNode(LinkedListNode<Entry> node)
            {
                _order.Remove(node);
                _map.Remove(node.Value.Key);
                _onRemoved?.Invoke(node.Value.Key, node.Value.Value);
            }

            private void PurgeExpired()
            {
                var now = _time.GetUtcNow();
                // entries are not ordered by expiry when ages are refreshed on get, so scan from the stale end until a live one is
                // found only for fixed-age caches; otherwise scan everything (the caches are bounded)
                var node = _order.Last;
                while (node != null)
                {
                    var prev = node.Previous;
                    if (node.Value.Expires <= now) RemoveNode(node);
                    node = prev;
                }
            }
        }
    }
}
