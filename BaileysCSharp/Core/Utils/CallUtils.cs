using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Baileys <c>callOfferCache</c> (messages-recv.ts): call offers by call id, so later stanzas of the call (accept, terminate, ...) can
    /// report <c>isVideo</c>/<c>isGroup</c>. Entries live 5 minutes (<c>DEFAULT_CACHE_TTLS.CALL_OFFER</c>), without refresh on read; time comes
    /// from a <see cref="TimeProvider"/>. Thread-safe.
    /// </summary>
    public sealed class CallOfferCache
    {
        public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
        // bound for a cache that is unbounded in Baileys (TTL only)
        private const int MaxEntries = 10_000;

        private readonly object _gate = new();
        private readonly Dictionary<string, (WaCallEvent Call, DateTimeOffset Expires)> _entries = new(StringComparer.Ordinal);
        private readonly TimeProvider _time;

        public CallOfferCache(TimeProvider? time = null)
        {
            _time = time ?? TimeProvider.System;
        }

        public int Count
        {
            get { lock (_gate) { PurgeExpired(); return _entries.Count; } }
        }

        public void Set(string callId, WaCallEvent call)
        {
            lock (_gate)
            {
                PurgeExpired();
                _entries[callId] = (call, _time.GetUtcNow() + Ttl);
                if (_entries.Count > MaxEntries)
                {
                    _entries.Remove(_entries.MinBy(e => e.Value.Expires).Key);
                }
            }
        }

        public WaCallEvent? Get(string callId)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(callId, out var entry))
                {
                    if (entry.Expires > _time.GetUtcNow())
                    {
                        return entry.Call;
                    }
                    _entries.Remove(callId);
                }
                return null;
            }
        }

        public void Delete(string callId)
        {
            lock (_gate) { _entries.Remove(callId); }
        }

        private void PurgeExpired()
        {
            var now = _time.GetUtcNow();
            foreach (var key in _entries.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToList())
            {
                _entries.Remove(key);
            }
        }
    }

    /// <summary>Call stanza handling: Baileys <c>handleCall</c>, <c>rejectCall</c> (messages-recv.ts), <c>createCallLink</c> (chats.ts) and <c>getCallStatusFromNode</c> (generics.ts).</summary>
    public static class CallUtils
    {
        /// <summary>Baileys <c>getCallStatusFromNode</c>: the status named by the tag of the call info child.</summary>
        public static string GetCallStatusFromNode(BinaryNode node)
        {
            switch (node.tag)
            {
                case "offer":
                case "offer_notice":
                    return WaCallStatus.Offer;
                case "terminate":
                    // fired when accepted/rejected/timeout/caller hangs up
                    return node.getattr("reason") == "timeout" ? WaCallStatus.Timeout : WaCallStatus.Terminate;
                case "preaccept":
                    return WaCallStatus.PreAccept;
                case "transport":
                    return WaCallStatus.Transport;
                case "relaylatency":
                    return WaCallStatus.RelayLatency;
                case "reject":
                    return WaCallStatus.Reject;
                case "accept":
                    return WaCallStatus.Accept;
                default:
                    return WaCallStatus.Ringing;
            }
        }

        /// <summary>
        /// The core of Baileys <c>handleCall</c>: builds the <see cref="WaCallEvent"/> of a <c>call</c> stanza, completing it from (and recording
        /// it in) <paramref name="offers"/>. Throws a <see cref="Boom"/> when the stanza has no call info child. The caller acks the stanza.
        /// </summary>
        /// <param name="now">Used as the date when the stanza has no <c>t</c> attribute (Baileys yields an invalid date there).</param>
        public static WaCallEvent ParseCallNode(BinaryNode node, CallOfferCache offers, DateTimeOffset now)
        {
            var infoChild = GetAllBinaryNodeChildren(node).FirstOrDefault()
                ?? throw new Boom("Missing call info in call node");

            var status = GetCallStatusFromNode(infoChild);
            var callId = infoChild.getattr("call-id") ?? "";
            var fromAttr = infoChild.getattr("from");
            var from = !string.IsNullOrEmpty(fromAttr) ? fromAttr : infoChild.getattr("call-creator") ?? "";

            var date = long.TryParse(node.getattr("t"), out var t) ? DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime : now.UtcDateTime;

            var call = new WaCallEvent
            {
                ChatId = node.getattr("from") ?? "",
                From = from,
                CallerPn = infoChild.getattr("caller_pn"),
                Id = callId,
                Date = date,
                Offline = !string.IsNullOrEmpty(node.getattr("offline")),
                Status = status,
            };

            if (status == WaCallStatus.RelayLatency)
            {
                var latencyValue = FirstNonEmpty(infoChild.getattr("latency"), infoChild.getattr("latency_ms"), infoChild.getattr("latency-ms"));
                if (latencyValue != null
                    && double.TryParse(latencyValue, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var latency)
                    && double.IsFinite(latency))
                {
                    call.LatencyMs = latency;
                }
            }

            if (status == WaCallStatus.Offer)
            {
                var groupJid = infoChild.getattr("group-jid");
                call.IsVideo = GetBinaryNodeChild(infoChild, "video") != null;
                call.IsGroup = infoChild.getattr("type") == "group" || !string.IsNullOrEmpty(groupJid);
                call.GroupJid = groupJid;
                offers.Set(call.Id, call with { });
            }

            var existing = offers.Get(call.Id);
            // use existing call info to populate this event
            if (existing != null)
            {
                call.IsVideo = existing.IsVideo;
                call.IsGroup = existing.IsGroup;
                call.CallerPn = !string.IsNullOrEmpty(call.CallerPn) ? call.CallerPn : existing.CallerPn;
                // later stanzas of a group call do not repeat the group
                if (!string.IsNullOrEmpty(existing.GroupJid))
                {
                    call.GroupJid = existing.GroupJid;
                }
            }

            // delete data once call has ended. A timeout keeps the offer: WhatsApp can send a terminate after a timeout without repeating the offer metadata.
            if (status is WaCallStatus.Reject or WaCallStatus.Accept or WaCallStatus.Terminate)
            {
                offers.Delete(call.Id);
            }

            return call;
        }

        /// <summary>
        /// The LID user of the call creator (<c>call-creator</c>, else the info child's <c>from</c>) when it is a LID or hosted LID, else null
        /// (Baileys <c>creatorLidUser</c>).
        /// </summary>
        public static string? GetCreatorLidUser(BinaryNode node)
        {
            var infoChild = GetAllBinaryNodeChildren(node).FirstOrDefault();
            if (infoChild == null) return null;
            var fromAttr = infoChild.getattr("from");
            var from = !string.IsNullOrEmpty(fromAttr) ? fromAttr : infoChild.getattr("call-creator") ?? "";
            var creatorAttr = infoChild.getattr("call-creator");
            var creator = !string.IsNullOrEmpty(creatorAttr) ? creatorAttr : from;
            return JidUtils.IsLidUser(creator) || JidUtils.IsHostedLidUser(creator) ? JidUtils.JidDecode(creator)?.User : null;
        }

        private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v));

        /// <summary>Baileys <c>rejectCall</c>: the <c>call</c> stanza with a <c>reject</c> child (no content), sent as a query.</summary>
        public static BinaryNode BuildRejectCallStanza(string meId, string callId, string callFrom)
        {
            return new BinaryNode("call")
            {
                attrs = new Dictionary<string, string>
                {
                    ["from"] = meId,
                    ["to"] = callFrom,
                },
                content = new[]
                {
                    new BinaryNode("reject")
                    {
                        attrs = new Dictionary<string, string>
                        {
                            ["call-id"] = callId,
                            ["call-creator"] = callFrom,
                            ["count"] = "0",
                        },
                    },
                },
            };
        }

        /// <summary>Baileys <c>createCallLink</c>: the <c>link_create</c> query; <paramref name="startTime"/> (an <c>event</c> child) is optional.</summary>
        public static BinaryNode BuildCreateCallLinkStanza(string messageTag, string type, long? startTime = null)
        {
            var linkCreate = new BinaryNode("link_create")
            {
                attrs = new Dictionary<string, string> { ["media"] = type },
            };
            if (startTime != null)
            {
                linkCreate.content = new[]
                {
                    new BinaryNode("event") { attrs = new Dictionary<string, string> { ["start_time"] = startTime.Value.ToString() } },
                };
            }
            return new BinaryNode("call")
            {
                attrs = new Dictionary<string, string>
                {
                    ["id"] = messageTag,
                    ["to"] = "@call",
                },
                content = new[] { linkCreate },
            };
        }
    }
}
