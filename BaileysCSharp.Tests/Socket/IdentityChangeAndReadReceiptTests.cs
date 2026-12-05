using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Proto;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// Identity-change handling (Baileys identity-change-handler.ts and its tests), identity storage (libsignal.ts saveIdentity)
    /// and read-receipt privacy (messages-send.ts readMessages, chats.ts privacy queries).
    /// </summary>
    public class IdentityChangeAndReadReceiptTests
    {
        private const string MeId = "27000000001@s.whatsapp.net";
        private const string MeLid = "9000000001@lid";
        private static ILogger Log => new DefaultLogger { Level = LogLevel.Fatal };

        private sealed class Harness
        {
            public Func<string, Task<bool>> ValidateSession = _ => Task.FromResult(true);
            public List<string> ValidateCalls = [];
            public List<(string[] Jids, bool Force)> AssertCalls = [];
            public Func<Task> AssertBehaviour = () => Task.CompletedTask;
            public List<string> Order = [];
            public FakeTimeProvider Time = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
            public IdentityDebounceCache Debounce;

            public Harness() => Debounce = new IdentityDebounceCache(Time);

            public IdentityChangeContext Context() => new()
            {
                MeId = MeId,
                MeLid = MeLid,
                ValidateSession = async jid => { ValidateCalls.Add(jid); return await ValidateSession(jid); },
                AssertSessions = async (jids, force) => { Order.Add("assert"); AssertCalls.Add((jids.ToArray(), force)); await AssertBehaviour(); },
                DebounceCache = Debounce,
                Logger = Log,
                OnBeforeSessionRefresh = jid => { Order.Add("before:" + jid); },
            };
        }

        private static BinaryNode IdentityNode(string? from, string? offline = null, bool withIdentity = true)
        {
            var node = new BinaryNode("notification", withIdentity ? new BinaryNode[] { new BinaryNode("identity", new byte[] { 1, 2, 3 }) } : []);
            if (from != null) node.attrs["from"] = from;
            node.attrs["type"] = "encrypt";
            if (offline != null) node.attrs["offline"] = offline;
            return node;
        }

        // ------------------------------------------------------------ handler

        [Test]
        public async Task CompanionDevice_IsSkipped()
        {
            var h = new Harness();
            var result = await IdentityChangeHandler.HandleAsync(IdentityNode("27123456789:5@s.whatsapp.net"), h.Context());
            Assert.That(result.Action, Is.EqualTo(IdentityChangeAction.SkippedCompanionDevice));
            Assert.That(result.Device, Is.EqualTo(5u));
            Assert.That(h.ValidateCalls, Is.Empty);
        }

        [Test]
        public async Task PrimaryDevice_IsRefreshed_ForcedForThatJid()
        {
            var h = new Harness();
            var result = await IdentityChangeHandler.HandleAsync(IdentityNode("27123456789@s.whatsapp.net"), h.Context());
            Assert.That(result.Action, Is.EqualTo(IdentityChangeAction.SessionRefreshed));
            Assert.That(h.AssertCalls, Has.Count.EqualTo(1));
            Assert.That(h.AssertCalls[0].Jids, Is.EqualTo(new[] { "27123456789@s.whatsapp.net" }));
            Assert.That(h.AssertCalls[0].Force, Is.True);
        }

        [TestCase(MeId)]
        [TestCase(MeLid)]
        public async Task SelfPrimary_IsSkipped(string from)
        {
            var h = new Harness();
            var result = await IdentityChangeHandler.HandleAsync(IdentityNode(from), h.Context());
            Assert.That(result.Action, Is.EqualTo(IdentityChangeAction.SkippedSelfPrimary));
            Assert.That(h.ValidateCalls, Is.Empty);
        }

        [Test]
        public async Task NoExistingSession_IsSkipped()
        {
            var h = new Harness { ValidateSession = _ => Task.FromResult(false) };
            var result = await IdentityChangeHandler.HandleAsync(IdentityNode("27123456789@s.whatsapp.net"), h.Context());
            Assert.That(result.Action, Is.EqualTo(IdentityChangeAction.SkippedNoSession));
            Assert.That(h.AssertCalls, Is.Empty);
        }

        [Test]
        public async Task OfflineNotification_SkipsTheRefresh_AndTheCallback()
        {
            var h = new Harness();
            var result = await IdentityChangeHandler.HandleAsync(IdentityNode("27123456789@s.whatsapp.net", offline: "0"), h.Context());
            Assert.That(result.Action, Is.EqualTo(IdentityChangeAction.SkippedOffline));
            Assert.That(h.AssertCalls, Is.Empty);
            Assert.That(h.Order, Is.Empty);
        }

        [Test]
        public async Task Debounce_SecondChangeOfTheSameJidIsIgnored_UntilTheTtlPassed()
        {
            var h = new Harness();
            var node = IdentityNode("27123456789@s.whatsapp.net");

            Assert.That((await IdentityChangeHandler.HandleAsync(node, h.Context())).Action, Is.EqualTo(IdentityChangeAction.SessionRefreshed));
            Assert.That((await IdentityChangeHandler.HandleAsync(node, h.Context())).Action, Is.EqualTo(IdentityChangeAction.Debounced));
            Assert.That(h.AssertCalls, Has.Count.EqualTo(1));

            h.Time.Advance(TimeSpan.FromSeconds(6));
            Assert.That((await IdentityChangeHandler.HandleAsync(node, h.Context())).Action, Is.EqualTo(IdentityChangeAction.SessionRefreshed));
            Assert.That(h.AssertCalls, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task Debounce_DifferentJidsAreIndependent()
        {
            var h = new Harness();
            await IdentityChangeHandler.HandleAsync(IdentityNode("1@s.whatsapp.net"), h.Context());
            await IdentityChangeHandler.HandleAsync(IdentityNode("2@s.whatsapp.net"), h.Context());
            Assert.That(h.AssertCalls, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task AssertSessionsFailure_IsReported_NotThrown()
        {
            var boom = new InvalidOperationException("nope");
            var h = new Harness { AssertBehaviour = () => throw boom };
            var result = await IdentityChangeHandler.HandleAsync(IdentityNode("27123456789@s.whatsapp.net"), h.Context());
            Assert.That(result.Action, Is.EqualTo(IdentityChangeAction.SessionRefreshFailed));
            Assert.That(result.Error, Is.SameAs(boom));
        }

        [Test]
        public void ValidateSessionFailure_Propagates()
        {
            var h = new Harness { ValidateSession = _ => throw new InvalidOperationException("db") };
            Assert.ThrowsAsync<InvalidOperationException>(() => IdentityChangeHandler.HandleAsync(IdentityNode("27123456789@s.whatsapp.net"), h.Context()));
        }

        [Test]
        public async Task MissingFromOrIdentityChild_AreReported()
        {
            var h = new Harness();
            Assert.That((await IdentityChangeHandler.HandleAsync(IdentityNode(null), h.Context())).Action, Is.EqualTo(IdentityChangeAction.InvalidNotification));
            Assert.That((await IdentityChangeHandler.HandleAsync(IdentityNode("1@s.whatsapp.net", withIdentity: false), h.Context())).Action, Is.EqualTo(IdentityChangeAction.NoIdentityNode));
        }

        [Test]
        public async Task LidJid_IsValidatedAsIs()
        {
            var h = new Harness();
            var result = await IdentityChangeHandler.HandleAsync(IdentityNode("12345@lid"), h.Context());
            Assert.That(h.ValidateCalls, Is.EqualTo(new[] { "12345@lid" }));
            Assert.That(result.Action, Is.EqualTo(IdentityChangeAction.SessionRefreshed));
        }

        [Test]
        public async Task BeforeSessionRefresh_FiresBeforeAssertSessions_AndOnlyWhenRefreshing()
        {
            var h = new Harness();
            await IdentityChangeHandler.HandleAsync(IdentityNode("27123456789@s.whatsapp.net"), h.Context());
            Assert.That(h.Order, Is.EqualTo(new[] { "before:27123456789@s.whatsapp.net", "assert" }));

            var skipped = new Harness { ValidateSession = _ => Task.FromResult(false) };
            await IdentityChangeHandler.HandleAsync(IdentityNode("a@s.whatsapp.net"), skipped.Context());
            await IdentityChangeHandler.HandleAsync(IdentityNode("b@s.whatsapp.net", offline: "0"), skipped.Context());
            await IdentityChangeHandler.HandleAsync(IdentityNode(MeId), skipped.Context());
            Assert.That(skipped.Order, Is.Empty);
        }

        // ------------------------------------------------------------ socket wiring

        private sealed class SocketFixture : IDisposable
        {
            public InMemorySignalKeyStore Keys { get; } = new();
            public WASocket Socket { get; }
            private readonly SocketConfig _config;

            public SocketFixture()
            {
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = "27000000001:3@s.whatsapp.net", LID = "9000000001:3@lid" };
                _config = new SocketConfig
                {
                    SessionName = "idchg-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = Keys },
                    Logger = new DefaultLogger { Level = LogLevel.Fatal },
                    TransportFactory = () => new FakeTransport(),
                };
                Socket = new WASocket(_config);
            }

            public void Dispose()
            {
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(_config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        [Test]
        public async Task Socket_EncryptNotificationWithIdentity_UsesTheHandlerContext()
        {
            using var f = new SocketFixture();

            // our own primary device (the creds carry a device suffix) is recognised as self
            var self = await f.Socket.HandleIdentityChange(IdentityNode("27000000001@s.whatsapp.net"));
            Assert.That(self.Action, Is.EqualTo(IdentityChangeAction.SkippedSelfPrimary));

            // a peer without a session: nothing to refresh
            var peer = await f.Socket.HandleIdentityChange(IdentityNode("27123456789@s.whatsapp.net"));
            Assert.That(peer.Action, Is.EqualTo(IdentityChangeAction.SkippedNoSession));

            // debounced afterwards
            var again = await f.Socket.HandleIdentityChange(IdentityNode("27123456789@s.whatsapp.net"));
            Assert.That(again.Action, Is.EqualTo(IdentityChangeAction.Debounced));
        }

        // ------------------------------------------------------------ identity storage

        private static SignalStorage NewStorage(out InMemorySignalKeyStore keys)
        {
            keys = new InMemorySignalKeyStore();
            return new SignalStorage(new AuthenticationState { Creds = AuthenticationUtils.InitAuthCreds(), Keys = keys });
        }

        [Test]
        public async Task SaveIdentity_NewContact_IsStored_AndReportedAsChanged()
        {
            var storage = NewStorage(out var keys);
            var key = Enumerable.Repeat((byte)5, 33).ToArray();

            Assert.That(await storage.SaveIdentityAsync("27123456789.0", key), Is.True);
            Assert.That(await storage.LoadIdentityKeyAsync("27123456789.0"), Is.EqualTo(key));
            Assert.That(await keys.GetOneAsync(SignalKeyTypes.IdentityKey, "27123456789.0"), Is.EqualTo(key));
        }

        [Test]
        public async Task SaveIdentity_SameKey_ReportsNoChange()
        {
            var storage = NewStorage(out _);
            var key = Enumerable.Repeat((byte)5, 33).ToArray();
            await storage.SaveIdentityAsync("27123456789.0", key);
            Assert.That(await storage.SaveIdentityAsync("27123456789.0", (byte[])key.Clone()), Is.False);
        }

        [Test]
        public async Task SaveIdentity_ChangedKey_ClearsTheSession_AndReplacesTheKey()
        {
            var storage = NewStorage(out var keys);
            await storage.SaveIdentityAsync("27123456789.0", Enumerable.Repeat((byte)5, 33).ToArray());
            await keys.SetOneAsync(SignalKeyTypes.Session, "27123456789.0", new SessionRecord());
            var newKey = Enumerable.Repeat((byte)6, 33).ToArray();

            Assert.That(await storage.SaveIdentityAsync("27123456789.0", newKey), Is.True);

            Assert.That(await keys.GetOneAsync(SignalKeyTypes.Session, "27123456789.0"), Is.Null);
            Assert.That(await storage.LoadIdentityKeyAsync("27123456789.0"), Is.EqualTo(newKey));
        }

        [Test]
        public void IsTrustedIdentity_StaysTrustOnFirstUse()
        {
            var storage = NewStorage(out _);
            Assert.That(storage.IsTrustedIdentity("x.0", ByteString.CopyFrom(new byte[33])), Is.True);
        }

        [Test]
        public void ExtractIdentityFromPkmsg_ReadsAVersion3Identity_AndRejectsTheRest()
        {
            var identity = Enumerable.Repeat((byte)9, 33).ToArray();
            var proto = new Textsecure.PreKeyWhisperMessage { IdentityKey = ByteString.CopyFrom(identity), RegistrationId = 1 }.ToByteArray();

            Assert.That(SignalRepository.ExtractIdentityFromPkmsg([0x33, .. proto]), Is.EqualTo(identity));
            Assert.That(SignalRepository.ExtractIdentityFromPkmsg([0x22, .. proto]), Is.Null);
            Assert.That(SignalRepository.ExtractIdentityFromPkmsg([0x33, 0xff, 0xff]), Is.Null);
            Assert.That(SignalRepository.ExtractIdentityFromPkmsg([0x33]), Is.Null);
            var shortKey = new Textsecure.PreKeyWhisperMessage { IdentityKey = ByteString.CopyFrom(new byte[32]) }.ToByteArray();
            Assert.That(SignalRepository.ExtractIdentityFromPkmsg([0x33, .. shortKey]), Is.Null);
        }

        // ------------------------------------------------------------ read receipts

        [TestCase("all", "read")]
        [TestCase("none", "read-self")]
        [TestCase("contacts", "read-self")]
        public void ReadReceiptType_FollowsTheReadReceiptsPrivacy(string value, string expected)
        {
            Assert.That(MessagesSendSocket.ReadReceiptType(new Dictionary<string, string> { ["readreceipts"] = value }), Is.EqualTo(expected));
        }

        [Test]
        public void ReadReceiptType_WithoutTheSetting_IsReadSelf()
        {
            Assert.That(MessagesSendSocket.ReadReceiptType(new Dictionary<string, string>()), Is.EqualTo("read-self"));
            Assert.That(MessagesSendSocket.ReadReceiptType(null), Is.EqualTo("read-self"));
        }

        [Test]
        public void ReceiptNode_Read_CarriesTimestampTypeAndRemainingIds()
        {
            var node = MessagesSendSocket.BuildReceiptNode("123@g.us", "27123456789@s.whatsapp.net", ["A", "B", "C"], "read-self", 1_800_000_000);

            Assert.That(node.tag, Is.EqualTo("receipt"));
            Assert.That(node.attrs, Is.EqualTo(new Dictionary<string, string>
            {
                ["id"] = "A", ["t"] = "1800000000", ["to"] = "123@g.us", ["participant"] = "27123456789@s.whatsapp.net", ["type"] = "read-self"
            }));
            var items = ((BinaryNode[])((BinaryNode)node.content!).content!).Select(n => n.attrs["id"]);
            Assert.That(items, Is.EqualTo(new[] { "B", "C" }));
        }

        [Test]
        public void ReceiptNode_DeliveryWithoutType_HasNoTypeOrTimestamp()
        {
            var node = MessagesSendSocket.BuildReceiptNode("27123456789@s.whatsapp.net", null, ["A"], "", 1);
            Assert.That(node.attrs, Is.EqualTo(new Dictionary<string, string> { ["id"] = "A", ["to"] = "27123456789@s.whatsapp.net" }));
            Assert.That(node.content, Is.Null);
        }

        [Test]
        public void SenderReceipt_LidChat_GoesToTheAuthorDevice()
        {
            var key = new MessageKey { RemoteJid = "150641817182376@lid", FromMe = true, Participant = "" };
            var participant = MessagesReceiveSocket.SenderReceiptParticipant(key, key.Participant, "272855514276008:13@lid");
            var node = MessagesSendSocket.BuildReceiptNode(key.RemoteJid, participant, ["A"], "sender", 1);
            Assert.That(node.attrs["recipient"], Is.EqualTo("150641817182376@lid"));
            Assert.That(node.attrs["to"], Is.EqualTo("272855514276008:13@lid"));
        }

        [Test]
        public void SenderReceipt_PnChatWithLidAlt_GoesToTheAuthorDevice()
        {
            var key = new MessageKey { RemoteJid = "27123456789@s.whatsapp.net", RemoteJidAlt = "150641817182376@lid", FromMe = true };
            Assert.That(MessagesReceiveSocket.SenderReceiptParticipant(key, "", "27000000001:2@s.whatsapp.net"), Is.EqualTo("27000000001:2@s.whatsapp.net"));
        }

        [Test]
        public void SenderReceipt_PnChatWithoutAlt_UsesTheRawKeyParticipant()
        {
            // Baileys: key.participant is the stanza participant attribute (absent in a 1:1 chat), the author is not used
            var key = new MessageKey { RemoteJid = "27123456789@s.whatsapp.net", FromMe = true };
            Assert.That(MessagesReceiveSocket.SenderReceiptParticipant(key, null, "27000000001:2@s.whatsapp.net"), Is.Null);
            Assert.That(MessagesReceiveSocket.SenderReceiptParticipant(key, "p@s.whatsapp.net", "x@s.whatsapp.net"), Is.EqualTo("p@s.whatsapp.net"));
        }

        [Test]
        public void ReceiptNode_Sender_SwapsRecipientAndTo()
        {
            var node = MessagesSendSocket.BuildReceiptNode("27123456789@s.whatsapp.net", "27000000001:2@s.whatsapp.net", ["A"], "sender", 1);
            Assert.That(node.attrs["recipient"], Is.EqualTo("27123456789@s.whatsapp.net"));
            Assert.That(node.attrs["to"], Is.EqualTo("27000000001:2@s.whatsapp.net"));
            Assert.That(node.attrs.ContainsKey("participant"), Is.False);
        }

        [Test]
        public void ReceiptNode_WithoutIds_Throws()
        {
            Assert.Throws<BaileysCSharp.Core.Exceptions.Boom>(() => MessagesSendSocket.BuildReceiptNode("a@s.whatsapp.net", null, [], "read", 1));
        }

        [Test]
        public void AggregateMessageKeysNotFromMe_GroupsByChatAndParticipant_AndSkipsOwnMessages()
        {
            var keys = new[]
            {
                new MessageKey { RemoteJid = "g@g.us", Id = "1", Participant = "p1@s.whatsapp.net" },
                new MessageKey { RemoteJid = "g@g.us", Id = "2", Participant = "p1@s.whatsapp.net" },
                new MessageKey { RemoteJid = "g@g.us", Id = "3", Participant = "p2@s.whatsapp.net" },
                new MessageKey { RemoteJid = "u@s.whatsapp.net", Id = "4" },
                new MessageKey { RemoteJid = "u@s.whatsapp.net", Id = "5", FromMe = true },
            };

            var groups = MessagesSendSocket.AggregateMessageKeysNotFromMe(keys);

            Assert.That(groups.Select(g => (g.Jid, g.Participant, string.Join(",", g.MessageIds))), Is.EqualTo(new[]
            {
                ("g@g.us", (string?)"p1@s.whatsapp.net", "1,2"),
                ("g@g.us", "p2@s.whatsapp.net", "3"),
                ("u@s.whatsapp.net", null, "4"),
            }));
        }

        // ------------------------------------------------------------ privacy settings

        [Test]
        public async Task FetchPrivacySettings_ReturnsTheCachedSettings_WithoutAQuery()
        {
            using var f = new SocketFixture();
            f.Socket.privacySettings = new Dictionary<string, string> { ["readreceipts"] = "all" };

            var settings = await f.Socket.FetchPrivacySettings();

            Assert.That(settings["readreceipts"], Is.EqualTo("all"));
        }

        [Test]
        public void FetchPrivacySettings_Forced_GoesToTheServer()
        {
            using var f = new SocketFixture();
            f.Socket.privacySettings = new Dictionary<string, string> { ["readreceipts"] = "all" };

            // the unconnected socket cannot answer: a forced fetch is not served from the cache
            Assert.CatchAsync<Exception>(async () => await f.Socket.FetchPrivacySettings(true).WaitAsync(TimeSpan.FromSeconds(10)));
        }

        [Test]
        public void ReadReceiptsValue_MapsToTheWireValue()
        {
            Assert.That(WAReadReceiptsValue.All.ToString().ToLowerInvariant(), Is.EqualTo("all"));
            Assert.That(WAPrivacyGroupAddValue.Contact_Blacklist.ToString().ToLowerInvariant(), Is.EqualTo("contact_blacklist"));
        }
    }
}
