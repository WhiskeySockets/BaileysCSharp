using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Signal;
using Microsoft.Extensions.Time.Testing;
using Proto;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>M8 part D (receiving), pure logic: decode details, revoke keys, device-sent unwrapping, identity-change guard, LID migration lock, call parsing.</summary>
    public class M8PartDUnitTests
    {
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };
        private const string MePn = "27000000001:3@s.whatsapp.net";
        private const string MeLid = "9000000001:3@lid";
        private const string PeerPn = "27123456789@s.whatsapp.net";
        private const string PeerLid = "150641817182376@lid";
        private const string Group = "120363000000000001@g.us";

        private static BinaryNode Stanza(Dictionary<string, string> attrs, string tag = "message") => new(tag) { attrs = attrs };

        private static MessageDecryptor Decode(BinaryNode n)
            => MessageDecoder.DecryptMessageNode(n, MePn, MeLid, new SignalRepository(Party.Create().Auth), Quiet);

        // ---------------------------------------------------------------- 11. decode

        [Test]
        public void Decode_MetaAiSender_IsAOneToOneChat()
        {
            var d = Decode(Stanza(new() { ["id"] = "B1", ["from"] = "867051314767696@bot", ["t"] = "5" }));
            Assert.That(d.Msg.Key.RemoteJid, Is.EqualTo("867051314767696@bot"));
            Assert.That(d.Msg.Key.FromMe, Is.False);
            Assert.That(d.Sender, Is.EqualTo("867051314767696@bot"), "a 1:1 sender is the author");
            Assert.That(d.Author, Is.EqualTo("867051314767696@bot"));
        }

        [Test]
        public void Decode_BroadcastChats_CarryTheParticipantAlt_NotRemoteJidAlt()
        {
            var d = Decode(Stanza(new() { ["id"] = "S1", ["from"] = "status@broadcast", ["participant"] = PeerLid, ["participant_pn"] = PeerPn, ["addressing_mode"] = "lid" }, "status"));
            Assert.That(d.Msg.Key.ParticipantAlt, Is.EqualTo(PeerPn));
            Assert.That(d.Msg.Key.RemoteJidAlt, Is.Null);

            var list = Decode(Stanza(new() { ["id"] = "S2", ["from"] = "123@broadcast", ["participant"] = PeerPn, ["participant_lid"] = PeerLid }));
            Assert.That(list.Msg.Key.ParticipantAlt, Is.EqualTo(PeerLid));
            Assert.That(list.Msg.Key.RemoteJidAlt, Is.Null);

            var chat = Decode(Stanza(new() { ["id"] = "C1", ["from"] = PeerLid, ["sender_pn"] = PeerPn, ["addressing_mode"] = "lid" }));
            Assert.That(chat.Msg.Key.RemoteJidAlt, Is.EqualTo(PeerPn));
            Assert.That(chat.Msg.Key.ParticipantAlt, Is.Null);
        }

        [Test]
        public void Decode_StatusFromMyOwnLid_IsMine()
        {
            var d = Decode(Stanza(new() { ["id"] = "S3", ["from"] = "status@broadcast", ["participant"] = MeLid }, "status"));
            Assert.That(d.Msg.Key.FromMe, Is.True);
            Assert.That(d.MsgType, Is.EqualTo("direct_peer_status"));
        }

        [Test]
        public void Decode_TakesTheStanzaTimestamp_WithoutDecrypting()
        {
            Assert.That(Decode(Stanza(new() { ["id"] = "T1", ["from"] = PeerPn, ["t"] = "1700000000" })).Msg.MessageTimestamp, Is.EqualTo(1700000000UL));
            Assert.That(Decode(Stanza(new() { ["id"] = "T2", ["from"] = PeerPn, ["t"] = "x" })).Msg.MessageTimestamp, Is.EqualTo(0UL));
        }

        [Test]
        public void Decode_NewsletterMessage_CarriesTheServerId()
        {
            var d = Decode(Stanza(new() { ["id"] = "N1", ["from"] = "120363@newsletter", ["server_id"] = "42" }));
            Assert.That(d.Msg.Key.ServerId, Is.EqualTo("42"));
            Assert.That(Decode(Stanza(new() { ["id"] = "N2", ["from"] = PeerPn, ["server_id"] = "42" })).Msg.Key.ServerId, Is.Null);
        }

        // ---------------------------------------------------------------- 10. revoke key

        private static MessageKey Key(string? remote, string? participant, string id, bool fromMe = false)
            => new() { RemoteJid = remote, Participant = participant ?? "", Id = id, FromMe = fromMe };

        [Test]
        public void RevokedKey_OfASelfRevoke_IsTheRevokeKeyWithTheRevokedId()
        {
            var key = MessageUpdate.GetRevokedMessageKey(Key(PeerPn, null, "REVOKE", false), new MessageKey { Id = "ORIG" }, MePn, MeLid);
            Assert.That(key.Id, Is.EqualTo("ORIG"));
            Assert.That(key.RemoteJid, Is.EqualTo(PeerPn));
            Assert.That(key.FromMe, Is.False);
        }

        [Test]
        public void RevokedKey_OfAnAdminRevoke_NamesTheOriginalSender()
        {
            var revoke = Key(Group, "9000000009@lid", "REVOKE");
            var target = new MessageKey { Id = "ORIG", Participant = PeerLid };
            var key = MessageUpdate.GetRevokedMessageKey(revoke, target, MePn, MeLid);
            Assert.That(key.Participant, Is.EqualTo(PeerLid));
            Assert.That(key.FromMe, Is.False);
            Assert.That(key.RemoteJid, Is.EqualTo(Group));
            Assert.That(key.Id, Is.EqualTo("ORIG"));
        }

        [TestCase("27000000001@s.whatsapp.net")]
        [TestCase("9000000001@lid")]
        public void RevokedKey_OfAnAdminRevokeOfMyMessage_IsFromMe_ForPnAndLid(string myForm)
        {
            var key = MessageUpdate.GetRevokedMessageKey(Key(Group, "9000000009@lid", "REVOKE"), new MessageKey { Id = "ORIG", Participant = myForm }, MePn, MeLid);
            Assert.That(key.FromMe, Is.True);
            Assert.That(key.Participant, Is.EqualTo(myForm));
        }

        [Test]
        public void RevokedKey_WhenTheSenderIsTheRevoker_KeepsTheRevokeKey()
        {
            var key = MessageUpdate.GetRevokedMessageKey(Key(Group, PeerLid, "REVOKE"), new MessageKey { Id = "ORIG", Participant = PeerLid }, MePn, MeLid);
            Assert.That(key.Participant, Is.EqualTo(PeerLid));
            Assert.That(key.Id, Is.EqualTo("ORIG"));
        }

        // ---------------------------------------------------------------- 14. device sent unwrap

        [Test]
        public void UnwrapDeviceSentMessage_MergesTheOuterContextIntoTheInnerOne()
        {
            var secret = Google.Protobuf.ByteString.CopyFrom(new byte[] { 9, 9, 9 });
            var wrapped = new Message
            {
                MessageContextInfo = new MessageContextInfo { MessageSecret = secret, DeviceListMetadataVersion = 2 },
                DeviceSentMessage = new Message.Types.DeviceSentMessage
                {
                    DestinationJid = PeerPn,
                    Message = new Message { Conversation = "hi", MessageContextInfo = new MessageContextInfo { DeviceListMetadataVersion = 3 } },
                },
            };

            var inner = MessageDecryptor.UnwrapDeviceSentMessage(wrapped);

            Assert.That(inner.Conversation, Is.EqualTo("hi"));
            Assert.That(inner.MessageContextInfo.MessageSecret, Is.EqualTo(secret), "the secret of the outer context survives");
            Assert.That(inner.MessageContextInfo.DeviceListMetadataVersion, Is.EqualTo(3), "inner values win");
        }

        [Test]
        public void UnwrapDeviceSentMessage_WithoutAnOuterContext_ReturnsTheInnerAsIs_AndPlainMessagesUntouched()
        {
            var inner = new Message { Conversation = "x", MessageContextInfo = new MessageContextInfo { DeviceListMetadataVersion = 3 } };
            var wrapped = new Message { DeviceSentMessage = new Message.Types.DeviceSentMessage { Message = inner } };
            Assert.That(MessageDecryptor.UnwrapDeviceSentMessage(wrapped), Is.SameAs(inner));
            Assert.That(inner.MessageContextInfo.DeviceListMetadataVersion, Is.EqualTo(3));

            var plain = new Message { Conversation = "p" };
            Assert.That(MessageDecryptor.UnwrapDeviceSentMessage(plain), Is.SameAs(plain));
        }

        [Test]
        public void UnwrapDeviceSentMessage_KeepsTheOuterThreadsWhenTheInnerHasNone()
        {
            var thread = new ThreadID { ThreadType = ThreadID.Types.ThreadType.Unknown };
            var outer = new MessageContextInfo();
            outer.ThreadId.Add(thread);
            var wrapped = new Message
            {
                MessageContextInfo = outer,
                DeviceSentMessage = new Message.Types.DeviceSentMessage { Message = new Message { Conversation = "x", MessageContextInfo = new MessageContextInfo { DeviceListMetadataVersion = 1 } } },
            };

            var merged = MessageDecryptor.UnwrapDeviceSentMessage(wrapped).MessageContextInfo;
            Assert.That(merged.ThreadId, Has.Count.EqualTo(1));
        }

        // ---------------------------------------------------------------- 13. identity in flight

        [Test]
        public async Task IdentityChange_WhileARefreshIsInFlight_IsReportedDebounced_EvenAfterTheTtl()
        {
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
            var debounce = new IdentityDebounceCache(time);
            var release = new TaskCompletionSource();
            var asserts = 0;
            IdentityChangeContext Ctx() => new()
            {
                MeId = MePn,
                MeLid = MeLid,
                ValidateSession = _ => Task.FromResult(true),
                AssertSessions = async (_, _) => { Interlocked.Increment(ref asserts); await release.Task; },
                DebounceCache = debounce,
                Logger = Quiet,
            };
            var node = new BinaryNode("notification", [new BinaryNode("identity", new byte[] { 1 })]) { attrs = { ["from"] = PeerPn, ["type"] = "encrypt" } };

            var first = IdentityChangeHandler.HandleAsync(node, Ctx());
            Assert.That(SpinWait.SpinUntil(() => asserts == 1, TimeSpan.FromSeconds(5)), Is.True);

            time.Advance(TimeSpan.FromSeconds(30)); // the debounce TTL has elapsed
            var second = await IdentityChangeHandler.HandleAsync(node, Ctx());
            Assert.That(second.Action, Is.EqualTo(IdentityChangeAction.Debounced));
            Assert.That(asserts, Is.EqualTo(1), "no second refresh while one runs");

            release.SetResult();
            Assert.That((await first).Action, Is.EqualTo(IdentityChangeAction.SessionRefreshed));

            time.Advance(TimeSpan.FromSeconds(30));
            Assert.That((await IdentityChangeHandler.HandleAsync(node, Ctx())).Action, Is.EqualTo(IdentityChangeAction.SessionRefreshed), "the in-flight mark is cleared afterwards");
        }

        [Test]
        public async Task IdentityChange_InFlightMarkIsClearedWhenTheRefreshFails()
        {
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
            var debounce = new IdentityDebounceCache(time);
            var inFlight = new HashSet<string>();
            var ctx = new IdentityChangeContext
            {
                ValidateSession = _ => Task.FromResult(true),
                AssertSessions = (_, _) => throw new IOException("boom"),
                DebounceCache = debounce,
                InFlightRefreshes = inFlight,
                Logger = Quiet,
            };
            var node = new BinaryNode("notification", [new BinaryNode("identity", new byte[] { 1 })]) { attrs = { ["from"] = PeerPn } };

            var result = await IdentityChangeHandler.HandleAsync(node, ctx);

            Assert.That(result.Action, Is.EqualTo(IdentityChangeAction.SessionRefreshFailed));
            Assert.That(inFlight, Is.Empty);
        }

        // ---------------------------------------------------------------- 12. LID migration lock

        [Test]
        public async Task EnvelopeMapping_ParallelStanzas_MigrateOnce()
        {
            var me = Party.Create();
            using var repo = new SignalRepository(me.Auth);
            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle());
            await repo.Keys.SetOneAsync(SignalKeyTypes.DeviceList, "27123456789", new[] { "0" });
            var stanza = Stanza(new() { ["id"] = "E", ["from"] = PeerPn, ["sender_lid"] = PeerLid });

            await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => MessageDecryptor.StoreMappingFromEnvelopeAsync(stanza, PeerPn, repo, PeerPn, Quiet)));

            Assert.That(await repo.LidMapping.GetPnForLidAsync(PeerLid), Does.StartWith("27123456789"));
            Assert.That(await repo.Keys.GetOneAsync(SignalKeyTypes.Session, "150641817182376_1.0"), Is.Not.Null);
            Assert.That(await repo.Keys.GetOneAsync(SignalKeyTypes.Session, "27123456789.0"), Is.Null);
        }

        // ---------------------------------------------------------------- 9. calls

        private static BinaryNode Call(string status, Dictionary<string, string> info, string? t = "1700000000")
        {
            var node = new BinaryNode("call") { attrs = { ["from"] = "27999@s.whatsapp.net", ["id"] = "X" } };
            if (t != null) node.attrs["t"] = t;
            info["call-id"] = "CALL1";
            node.content = new[] { new BinaryNode(status) { attrs = info } };
            return node;
        }

        [Test]
        public void CreatorLidUser_IsTheLidOfTheCallCreator()
        {
            Assert.That(CallUtils.GetCreatorLidUser(Call("offer", new() { ["call-creator"] = "9000000009:7@lid" })), Is.EqualTo("9000000009"));
            Assert.That(CallUtils.GetCreatorLidUser(Call("offer", new() { ["call-creator"] = "9000000009:99@hosted.lid" })), Is.EqualTo("9000000009"));
            Assert.That(CallUtils.GetCreatorLidUser(Call("offer", new() { ["call-creator"] = PeerPn })), Is.Null);
            Assert.That(CallUtils.GetCreatorLidUser(Call("ringing", new() { ["from"] = "9000000009@lid" })), Is.EqualTo("9000000009"), "falls back to from");
            Assert.That(CallUtils.GetCreatorLidUser(new BinaryNode("call")), Is.Null);
        }

        [Test]
        public void Call_WithoutT_FallsBackToNow()
        {
            var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
            var call = CallUtils.ParseCallNode(Call("offer", new() { ["call-creator"] = PeerPn }, t: null), new CallOfferCache(), now);
            Assert.That(call.Date, Is.EqualTo(now.UtcDateTime));
        }
    }
}
