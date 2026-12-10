using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Microsoft.Extensions.Time.Testing;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>Call handling (Baileys messages-recv.ts handleCall/rejectCall, chats.ts createCallLink, generics.ts getCallStatusFromNode).</summary>
    public class CallHandlingTests
    {
        private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        private const string Caller = "27111111111@s.whatsapp.net";
        private const string Chat = "27111111111@s.whatsapp.net";

        private static BinaryNode Call(string childTag, Dictionary<string, string>? childAttrs = null, BinaryNode[]? childContent = null,
            string? t = "1800000100", bool offline = false, string from = Chat)
        {
            var attrs = new Dictionary<string, string> { ["call-id"] = "CALL1", ["call-creator"] = Caller };
            if (childAttrs != null)
            {
                foreach (var kv in childAttrs) attrs[kv.Key] = kv.Value;
            }
            var child = new BinaryNode(childTag) { attrs = attrs };
            if (childContent != null) child.content = childContent;
            var node = new BinaryNode("call") { attrs = new Dictionary<string, string> { ["from"] = from, ["id"] = "STANZA1" }, content = new[] { child } };
            if (t != null) node.attrs["t"] = t;
            if (offline) node.attrs["offline"] = "0";
            return node;
        }

        private static CallOfferCache Cache(FakeTimeProvider? time = null) => new(time ?? new FakeTimeProvider(Start));

        private static WaCallEvent Parse(BinaryNode node, CallOfferCache cache) => CallUtils.ParseCallNode(node, cache, Start);

        // ------------------------------------------------------------ status mapping

        [TestCase("offer", null, "offer")]
        [TestCase("offer_notice", null, "offer")]
        [TestCase("terminate", null, "terminate")]
        [TestCase("terminate", "timeout", "timeout")]
        [TestCase("terminate", "busy", "terminate")]
        [TestCase("preaccept", null, "preaccept")]
        [TestCase("transport", null, "transport")]
        [TestCase("relaylatency", null, "relaylatency")]
        [TestCase("reject", null, "reject")]
        [TestCase("accept", null, "accept")]
        [TestCase("ringing", null, "ringing")]
        [TestCase("something_else", null, "ringing")]
        public void CallStatus_FollowsTheChildTag(string tag, string? reason, string expected)
        {
            var node = new BinaryNode(tag);
            if (reason != null) node.attrs["reason"] = reason;
            Assert.That(CallUtils.GetCallStatusFromNode(node), Is.EqualTo(expected));
        }

        // ------------------------------------------------------------ parsing

        [Test]
        public void Offer_AudioOneToOne()
        {
            var call = Parse(Call("offer", new() { ["from"] = Caller, ["caller_pn"] = "27111111111@s.whatsapp.net" }), Cache());

            Assert.That(call.ChatId, Is.EqualTo(Chat));
            Assert.That(call.From, Is.EqualTo(Caller));
            Assert.That(call.CallerPn, Is.EqualTo("27111111111@s.whatsapp.net"));
            Assert.That(call.Id, Is.EqualTo("CALL1"));
            Assert.That(call.Status, Is.EqualTo(WaCallStatus.Offer));
            Assert.That(call.IsVideo, Is.False);
            Assert.That(call.IsGroup, Is.False);
            Assert.That(call.GroupJid, Is.Null);
            Assert.That(call.Offline, Is.False);
            Assert.That(call.Date, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1800000100).UtcDateTime));
        }

        [Test]
        public void Offer_WithAVideoChild_IsVideo()
        {
            var call = Parse(Call("offer", childContent: [new BinaryNode("video")]), Cache());
            Assert.That(call.IsVideo, Is.True);
        }

        [Test]
        public void Offer_GroupByTypeOrByGroupJid()
        {
            var byType = Parse(Call("offer", new() { ["type"] = "group" }), Cache());
            Assert.That(byType.IsGroup, Is.True);
            Assert.That(byType.GroupJid, Is.Null);

            var byJid = Parse(Call("offer", new() { ["group-jid"] = "120363000000000000@g.us" }), Cache());
            Assert.That(byJid.IsGroup, Is.True);
            Assert.That(byJid.GroupJid, Is.EqualTo("120363000000000000@g.us"));
        }

        [Test]
        public void From_FallsBackToTheCallCreator()
        {
            var call = Parse(Call("offer"), Cache());
            Assert.That(call.From, Is.EqualTo(Caller));
        }

        [Test]
        public void OfflineFlag_FollowsTheOfflineAttribute()
        {
            Assert.That(Parse(Call("offer", offline: true), Cache()).Offline, Is.True);
            Assert.That(Parse(Call("offer", offline: false), Cache()).Offline, Is.False);
        }

        [Test]
        public void MissingTimestamp_FallsBackToNow()
        {
            var call = Parse(Call("offer", t: null), Cache());
            Assert.That(call.Date, Is.EqualTo(Start.UtcDateTime));
        }

        [Test]
        public void RelayLatency_ReadsTheLatencyAttributeVariants()
        {
            Assert.That(Parse(Call("relaylatency", new() { ["latency"] = "42" }), Cache()).LatencyMs, Is.EqualTo(42));
            Assert.That(Parse(Call("relaylatency", new() { ["latency_ms"] = "17.5" }), Cache()).LatencyMs, Is.EqualTo(17.5));
            Assert.That(Parse(Call("relaylatency", new() { ["latency-ms"] = "9" }), Cache()).LatencyMs, Is.EqualTo(9));
            Assert.That(Parse(Call("relaylatency", new() { ["latency"] = "abc" }), Cache()).LatencyMs, Is.Null);
            Assert.That(Parse(Call("relaylatency"), Cache()).LatencyMs, Is.Null);
            Assert.That(Parse(Call("transport", new() { ["latency"] = "5" }), Cache()).LatencyMs, Is.Null, "only relaylatency carries it");
        }

        [Test]
        public void NodeWithoutACallInfoChild_Throws()
        {
            var node = new BinaryNode("call") { attrs = new Dictionary<string, string> { ["from"] = Chat } };
            Assert.Throws<Boom>(() => Parse(node, Cache()));
        }

        // ------------------------------------------------------------ offer cache lifecycle

        [Test]
        public void LaterStanzas_InheritVideoAndGroupFromTheCachedOffer()
        {
            var cache = Cache();
            Parse(Call("offer", new() { ["group-jid"] = "120363000000000000@g.us", ["caller_pn"] = "27999@s.whatsapp.net" }, [new BinaryNode("video")]), cache);

            var ringing = Parse(Call("ringing"), cache);
            Assert.That(ringing.IsVideo, Is.True);
            Assert.That(ringing.IsGroup, Is.True);
            Assert.That(ringing.CallerPn, Is.EqualTo("27999@s.whatsapp.net"), "callerPn is filled from the offer when the stanza has none");
            Assert.That(ringing.GroupJid, Is.EqualTo("120363000000000000@g.us"), "groupJid is carried across the call updates");
            Assert.That(cache.Count, Is.EqualTo(1));

            var own = Parse(Call("preaccept", new() { ["caller_pn"] = "27888@s.whatsapp.net" }), cache);
            Assert.That(own.CallerPn, Is.EqualTo("27888@s.whatsapp.net"), "an own callerPn wins");
        }

        [TestCase("accept")]
        [TestCase("reject")]
        [TestCase("terminate")]
        public void TerminalStatuses_ReportTheCachedInfoAndEvictTheOffer(string tag)
        {
            var cache = Cache();
            Parse(Call("offer", childContent: [new BinaryNode("video")]), cache);

            var end = Parse(Call(tag), cache);
            Assert.That(end.IsVideo, Is.True);
            Assert.That(cache.Count, Is.EqualTo(0));
            Assert.That(cache.Get("CALL1"), Is.Null);

            // after eviction nothing is inherited any more
            Assert.That(Parse(Call("ringing"), cache).IsVideo, Is.Null);
        }

        [Test]
        public void TimeoutTerminate_KeepsTheOffer_ForALaterTerminate()
        {
            var cache = Cache();
            Parse(Call("offer"), cache);
            var end = Parse(Call("terminate", new() { ["reason"] = "timeout" }), cache);
            Assert.That(end.Status, Is.EqualTo(WaCallStatus.Timeout));
            Assert.That(cache.Count, Is.EqualTo(1), "WhatsApp can send a terminate after a timeout without repeating the offer metadata");
            Assert.That(Parse(Call("terminate"), cache).Status, Is.EqualTo(WaCallStatus.Terminate));
            Assert.That(cache.Count, Is.EqualTo(0));
        }

        [Test]
        public void NonTerminalStatuses_KeepTheOffer()
        {
            var cache = Cache();
            Parse(Call("offer"), cache);
            foreach (var tag in new[] { "ringing", "preaccept", "transport", "relaylatency" })
            {
                Parse(Call(tag), cache);
            }
            Assert.That(cache.Count, Is.EqualTo(1));
        }

        [Test]
        public void StanzaWithoutAnOffer_HasNoVideoOrGroupInfo()
        {
            var call = Parse(Call("terminate"), Cache());
            Assert.That(call.IsVideo, Is.Null);
            Assert.That(call.IsGroup, Is.Null);
        }

        [Test]
        public void Offers_ExpireAfterFiveMinutes()
        {
            var time = new FakeTimeProvider(Start);
            var cache = Cache(time);
            Parse(Call("offer", childContent: [new BinaryNode("video")]), cache);

            time.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
            Assert.That(cache.Get("CALL1"), Is.Not.Null);

            time.Advance(TimeSpan.FromSeconds(2));
            Assert.That(cache.Get("CALL1"), Is.Null);
            Assert.That(cache.Count, Is.EqualTo(0));
            Assert.That(Parse(Call("terminate"), cache).IsVideo, Is.Null);
        }

        [Test]
        public void ADifferentCallId_HasItsOwnEntry()
        {
            var cache = Cache();
            Parse(Call("offer", childContent: [new BinaryNode("video")]), cache);
            var other = Call("offer");
            ((BinaryNode[])other.content)[0].attrs["call-id"] = "CALL2";
            Parse(other, cache);

            Assert.That(cache.Count, Is.EqualTo(2));
            Assert.That(cache.Get("CALL1")!.IsVideo, Is.True);
            Assert.That(cache.Get("CALL2")!.IsVideo, Is.False);
        }

        // ------------------------------------------------------------ stanzas

        [Test]
        public void RejectCall_HasTheBaileysShape()
        {
            var stanza = CallUtils.BuildRejectCallStanza("27000000001:3@s.whatsapp.net", "CALL1", Caller);

            Assert.That(stanza.tag, Is.EqualTo("call"));
            Assert.That(stanza.attrs, Is.EqualTo(new Dictionary<string, string> { ["from"] = "27000000001:3@s.whatsapp.net", ["to"] = Caller }));
            var reject = GetAllBinaryNodeChildren(stanza).Single();
            Assert.That(reject.tag, Is.EqualTo("reject"));
            Assert.That(reject.attrs, Is.EqualTo(new Dictionary<string, string> { ["call-id"] = "CALL1", ["call-creator"] = Caller, ["count"] = "0" }));
            Assert.That(reject.content, Is.Null);
            Assert.DoesNotThrow(() => BufferWriter.EncodeBinaryNode(stanza));
        }

        [Test]
        public void CreateCallLink_HasTheBaileysShape()
        {
            var plain = CallUtils.BuildCreateCallLinkStanza("T1", "video");
            Assert.That(plain.tag, Is.EqualTo("call"));
            Assert.That(plain.attrs, Is.EqualTo(new Dictionary<string, string> { ["id"] = "T1", ["to"] = "@call" }));
            var link = GetBinaryNodeChild(plain, "link_create")!;
            Assert.That(link.attrs, Is.EqualTo(new Dictionary<string, string> { ["media"] = "video" }));
            Assert.That(link.content, Is.Null);

            var scheduled = CallUtils.BuildCreateCallLinkStanza("T2", "audio", 1800000500);
            var ev = GetBinaryNodeChild(GetBinaryNodeChild(scheduled, "link_create"), "event")!;
            Assert.That(ev.attrs, Is.EqualTo(new Dictionary<string, string> { ["start_time"] = "1800000500" }));
            Assert.DoesNotThrow(() => BufferWriter.EncodeBinaryNode(scheduled));
        }
    }
}
