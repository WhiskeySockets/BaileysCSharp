using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using Proto;
using static Proto.Message.Types;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Baileys <c>placeholderResendCache</c> (chats.ts): message ids with an outstanding placeholder resend request, mapped to the metadata of the
    /// original (undecryptable) message when there is some. Entries live one hour (<c>DEFAULT_CACHE_TTLS.MSG_RETRY</c>); time comes from a
    /// <see cref="TimeProvider"/>. Thread-safe.
    /// </summary>
    public sealed class PlaceholderResendCache
    {
        public static readonly TimeSpan Ttl = TimeSpan.FromHours(1);
        // bound for a cache that is unbounded in Baileys (TTL only)
        private const int MaxEntries = 10_000;

        private readonly object _gate = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly TimeProvider _time;

        private sealed record Entry(WebMessageInfo? Data, DateTimeOffset Expires);

        public PlaceholderResendCache(TimeProvider? time = null)
        {
            _time = time ?? TimeProvider.System;
        }

        public int Count
        {
            get { lock (_gate) { PurgeExpired(); return _entries.Count; } }
        }

        /// <summary>Whether a resend of <paramref name="messageId"/> is outstanding (Baileys: the cached value is truthy).</summary>
        public bool Contains(string messageId) => TryGet(messageId, out _);

        /// <summary>The metadata cached with the request; <paramref name="data"/> is null for an entry stored without any (Baileys <c>true</c>).</summary>
        public bool TryGet(string messageId, out WebMessageInfo? data)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(messageId, out var entry))
                {
                    if (entry.Expires > _time.GetUtcNow())
                    {
                        data = entry.Data;
                        return true;
                    }
                    _entries.Remove(messageId);
                }
            }
            data = null;
            return false;
        }

        public void Set(string messageId, WebMessageInfo? data)
        {
            lock (_gate)
            {
                PurgeExpired();
                _entries[messageId] = new Entry(data, _time.GetUtcNow() + Ttl);
                if (_entries.Count > MaxEntries)
                {
                    var oldest = _entries.MinBy(e => e.Value.Expires).Key;
                    _entries.Remove(oldest);
                }
            }
        }

        public bool Remove(string messageId)
        {
            lock (_gate) return _entries.Remove(messageId);
        }

        private void PurgeExpired()
        {
            var now = _time.GetUtcNow();
            List<string>? expired = null;
            foreach (var (key, entry) in _entries)
            {
                if (entry.Expires <= now) (expired ??= []).Add(key);
            }
            if (expired != null)
            {
                foreach (var key in expired) _entries.Remove(key);
            }
        }
    }

    /// <summary>
    /// Baileys <c>fetchMessageHistory</c> / <c>requestPlaceholderResend</c> (messages-recv.ts): asks our primary device, through a peer data
    /// operation message, for the content of a message we could not decrypt or for older history. Placeholder requests are deduplicated per
    /// message id through the <see cref="PlaceholderResendCache"/>.
    /// </summary>
    internal sealed class PlaceholderResender
    {
        /// <summary>Returned when the message arrived while the request was waiting to be sent.</summary>
        public const string Resolved = "RESOLVED";
        /// <summary>The request is only sent after this delay, giving the message a chance to arrive on its own.</summary>
        public static readonly TimeSpan SendDelay = TimeSpan.FromSeconds(2);
        /// <summary>A request that was not answered by then is dropped from the cache (the phone is possibly offline).</summary>
        public static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(8);

        private readonly PlaceholderResendCache _cache;
        private readonly Func<Message.Types.PeerDataOperationRequestMessage, Task<string>> _send;
        private readonly Func<bool> _isAuthenticated;
        private readonly TimeProvider _time;
        private readonly ILogger _logger;

        public PlaceholderResender(
            PlaceholderResendCache cache,
            Func<Message.Types.PeerDataOperationRequestMessage, Task<string>> send,
            Func<bool> isAuthenticated,
            TimeProvider time,
            ILogger logger)
        {
            _cache = cache;
            _send = send;
            _isAuthenticated = isAuthenticated;
            _time = time;
            _logger = logger;
        }

        /// <summary>The <c>HISTORY_SYNC_ON_DEMAND</c> request of Baileys <c>fetchMessageHistory</c>.</summary>
        public static Message.Types.PeerDataOperationRequestMessage BuildHistorySyncRequest(int count, MessageKey oldestMsgKey, long oldestMsgTimestampMs)
        {
            return new Message.Types.PeerDataOperationRequestMessage
            {
                HistorySyncOnDemandRequest = new Message.Types.PeerDataOperationRequestMessage.Types.HistorySyncOnDemandRequest
                {
                    ChatJid = oldestMsgKey.RemoteJid ?? "",
                    OldestMsgFromMe = oldestMsgKey.FromMe,
                    OldestMsgId = oldestMsgKey.Id ?? "",
                    OldestMsgTimestampMs = oldestMsgTimestampMs,
                    OnDemandMsgCount = count,
                },
                PeerDataOperationRequestType = PeerDataOperationRequestType.HistorySyncOnDemand,
            };
        }

        /// <summary>The <c>PLACEHOLDER_MESSAGE_RESEND</c> request of Baileys <c>requestPlaceholderResend</c>.</summary>
        public static Message.Types.PeerDataOperationRequestMessage BuildPlaceholderResendRequest(MessageKey messageKey)
        {
            var request = new Message.Types.PeerDataOperationRequestMessage
            {
                PeerDataOperationRequestType = PeerDataOperationRequestType.PlaceholderMessageResend,
            };
            request.PlaceholderMessageResendRequest.Add(new Message.Types.PeerDataOperationRequestMessage.Types.PlaceholderMessageResendRequest
            {
                MessageKey = messageKey,
            });
            return request;
        }

        /// <summary>Baileys <c>fetchMessageHistory</c>: returns the id of the peer message.</summary>
        public Task<string> FetchMessageHistoryAsync(int count, MessageKey oldestMsgKey, long oldestMsgTimestampMs)
        {
            if (!_isAuthenticated())
            {
                throw new Boom("Not authenticated");
            }

            return _send(BuildHistorySyncRequest(count, oldestMsgKey, oldestMsgTimestampMs));
        }

        /// <summary>
        /// Baileys <c>requestPlaceholderResend</c>. Returns null when a resend of the message was already requested, <see cref="Resolved"/> when the
        /// message arrived during the 2 s wait, else the id of the peer message that carries the request. <paramref name="msgData"/> is the
        /// original message's metadata, kept so the response handler can preserve what the phone omits (LID details, timestamps, ...).
        /// </summary>
        public async Task<string?> RequestAsync(MessageKey messageKey, WebMessageInfo? msgData = null, CancellationToken ct = default)
        {
            if (!_isAuthenticated())
            {
                throw new Boom("Not authenticated");
            }

            var id = messageKey.Id ?? "";
            if (_cache.Contains(id))
            {
                _logger.Debug(new { messageKey = messageKey.Id }, "already requested resend");
                return null;
            }

            _cache.Set(id, msgData);

            await Task.Delay(SendDelay, _time, ct).ConfigureAwait(false);

            if (!_cache.Contains(id))
            {
                _logger.Debug(new { messageKey = messageKey.Id }, "message received while resend requested");
                return Resolved;
            }

            var pdoMessage = BuildPlaceholderResendRequest(messageKey);

            ITimer? timer = null;
            timer = DetachedTask.CreateTimer(_time, _ =>
            {
                timer?.Dispose();
                if (_cache.Remove(id))
                {
                    _logger.Debug(new { messageKey = messageKey.Id }, "PDO message without response after 8 seconds. Phone possibly offline");
                }
            }, ResponseTimeout);

            return await _send(pdoMessage).ConfigureAwait(false);
        }
    }
}
