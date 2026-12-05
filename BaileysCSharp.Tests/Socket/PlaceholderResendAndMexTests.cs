using System.Text;
using System.Text.Json;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Proto;
using static Proto.Message.Types;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// Placeholder resend / peer data operation messages (Baileys messages-recv.ts, messages-send.ts, process-message.ts), the generic MEX query
    /// (mex.ts) and the mex notification handler (messages-recv.ts handleMexNotification).
    /// </summary>
    public class PlaceholderResendAndMexTests
    {
        private const string MeId = "27000000001:3@s.whatsapp.net";
        private static ILogger Log => new DefaultLogger { Level = LogLevel.Fatal };
        private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        private static MessageKey Key(string id = "MSG1", string jid = "27123456789@s.whatsapp.net", bool fromMe = false, string? participant = null)
        {
            var key = new MessageKey { RemoteJid = jid, FromMe = fromMe, Id = id };
            if (participant != null) key.Participant = participant;
            return key;
        }

        // ------------------------------------------------------------ PDO request / peer message shape

        [Test]
        public void HistorySyncRequest_CarriesTheOldestMessageAndTheCount()
        {
            var request = PlaceholderResender.BuildHistorySyncRequest(50, Key("OLD", "123@g.us", true), 1_700_000_000_000);

            Assert.That(request.PeerDataOperationRequestType, Is.EqualTo(PeerDataOperationRequestType.HistorySyncOnDemand));
            var h = request.HistorySyncOnDemandRequest;
            Assert.That(h.ChatJid, Is.EqualTo("123@g.us"));
            Assert.That(h.OldestMsgId, Is.EqualTo("OLD"));
            Assert.That(h.OldestMsgFromMe, Is.True);
            Assert.That(h.OldestMsgTimestampMs, Is.EqualTo(1_700_000_000_000));
            Assert.That(h.OnDemandMsgCount, Is.EqualTo(50));
            Assert.That(request.PlaceholderMessageResendRequest, Is.Empty);
        }

        [Test]
        public void PlaceholderResendRequest_CarriesTheMessageKey()
        {
            var key = Key("ABC", "123@g.us", false, "27111@s.whatsapp.net");
            var request = PlaceholderResender.BuildPlaceholderResendRequest(key);

            Assert.That(request.PeerDataOperationRequestType, Is.EqualTo(PeerDataOperationRequestType.PlaceholderMessageResend));
            Assert.That(request.PlaceholderMessageResendRequest, Has.Count.EqualTo(1));
            Assert.That(request.PlaceholderMessageResendRequest[0].MessageKey, Is.EqualTo(key));
            Assert.That(request.HistorySyncOnDemandRequest, Is.Null);
        }

        [Test]
        public void PeerMessage_WrapsThePdoInAProtocolMessage()
        {
            var pdo = PlaceholderResender.BuildPlaceholderResendRequest(Key());
            var message = MessagesSendSocket.BuildPeerDataOperationMessage(pdo);

            Assert.That(message.ProtocolMessage.Type, Is.EqualTo(ProtocolMessage.Types.Type.PeerDataOperationRequestMessage));
            Assert.That(message.ProtocolMessage.PeerDataOperationRequestMessage, Is.EqualTo(pdo));
        }

        [Test]
        public void PeerRelayOptions_AreCategoryPeer_HighForcePush_AndAMetaNode()
        {
            var options = MessagesSendSocket.BuildPeerRelayOptions();

            Assert.That(options.AdditionalAttributes, Is.EqualTo(new Dictionary<string, string> { ["category"] = "peer", ["push_priority"] = "high_force" }));
            Assert.That(options.AdditionalNodes, Has.Count.EqualTo(1));
            Assert.That(options.AdditionalNodes![0].tag, Is.EqualTo("meta"));
            Assert.That(options.AdditionalNodes[0].attrs, Is.EqualTo(new Dictionary<string, string> { ["appdata"] = "default" }));
            Assert.That(options.Participant, Is.Null);
        }

        [Test]
        public void PeerStanza_CarriesOnlyTheFirstEncNode()
        {
            var enc = new BinaryNode("enc") { attrs = { ["v"] = "2", ["type"] = "msg" }, content = new byte[] { 1, 2 } };
            var second = new BinaryNode("enc") { attrs = { ["v"] = "2", ["type"] = "pkmsg" }, content = new byte[] { 3 } };
            var participants = new List<BinaryNode>
            {
                new("to") { attrs = { ["jid"] = "27000000001@s.whatsapp.net" }, content = new[] { enc } },
                new("to") { attrs = { ["jid"] = "27000000001:5@s.whatsapp.net" }, content = new[] { second } },
            };

            Assert.That(MessagesSendSocket.PeerEncNode(participants), Is.SameAs(enc));
            Assert.That(MessagesSendSocket.PeerEncNode([]), Is.Null);
            Assert.That(MessagesSendSocket.PeerEncNode([new BinaryNode("to")]), Is.Null);
        }

        // ------------------------------------------------------------ placeholder resend: gating, dedupe, timing

        private sealed class ResendHarness
        {
            public FakeTimeProvider Time = new(Start);
            public PlaceholderResendCache Cache;
            public List<PeerDataOperationRequestMessage> Sent = [];
            public Func<PeerDataOperationRequestMessage, Task<string>> Send;
            public bool Authenticated = true;
            public PlaceholderResender Resender;

            public ResendHarness()
            {
                Cache = new PlaceholderResendCache(Time);
                Send = m => Task.FromResult("PEER-" + Sent.Count);
                Resender = new PlaceholderResender(Cache, m => { Sent.Add(m); return Send(m); }, () => Authenticated, Time, Log);
            }

            /// <summary>Runs a request to the point where the PDO was handed to the sender.</summary>
            public async Task<string?> RequestAsync(MessageKey key, WebMessageInfo? data = null)
            {
                var task = Resender.RequestAsync(key, data);
                Time.Advance(PlaceholderResender.SendDelay);
                return await task.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        [Test]
        public void Request_WhenNotAuthenticated_Throws_AndCachesNothing()
        {
            var h = new ResendHarness { Authenticated = false };
            Assert.ThrowsAsync<Boom>(() => h.Resender.RequestAsync(Key()));
            Assert.That(h.Cache.Count, Is.EqualTo(0));
            Assert.Throws<Boom>(() => h.Resender.FetchMessageHistoryAsync(10, Key(), 1));
        }

        [Test]
        public async Task Request_WaitsTwoSeconds_ThenSendsThePlaceholderResendRequest()
        {
            var h = new ResendHarness();
            var task = h.Resender.RequestAsync(Key("MSG1"));

            Assert.That(h.Cache.Contains("MSG1"), Is.True, "the message is registered immediately");
            h.Time.Advance(TimeSpan.FromMilliseconds(1999));
            await Task.Delay(50);
            Assert.That(h.Sent, Is.Empty);

            h.Time.Advance(TimeSpan.FromMilliseconds(1));
            var id = await task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(id, Is.EqualTo("PEER-1"));
            Assert.That(h.Sent, Has.Count.EqualTo(1));
            Assert.That(h.Sent[0].PeerDataOperationRequestType, Is.EqualTo(PeerDataOperationRequestType.PlaceholderMessageResend));
            Assert.That(h.Sent[0].PlaceholderMessageResendRequest[0].MessageKey.Id, Is.EqualTo("MSG1"));
        }

        [Test]
        public async Task Request_ForTheSameMessageAgain_IsDeduplicated()
        {
            var h = new ResendHarness();
            var first = h.Resender.RequestAsync(Key("MSG1"));

            // while the first one is still waiting, and after it was sent
            Assert.That(await h.Resender.RequestAsync(Key("MSG1")), Is.Null);
            h.Time.Advance(PlaceholderResender.SendDelay);
            await first.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(await h.Resender.RequestAsync(Key("MSG1")), Is.Null);

            Assert.That(h.Sent, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task Request_DifferentMessages_AreIndependent()
        {
            var h = new ResendHarness();
            await h.RequestAsync(Key("A"));
            await h.RequestAsync(Key("B"));
            Assert.That(h.Sent.Select(s => s.PlaceholderMessageResendRequest[0].MessageKey.Id), Is.EqualTo(new[] { "A", "B" }));
        }

        [Test]
        public async Task Request_WhenTheMessageArrivesDuringTheWait_IsResolvedWithoutSending()
        {
            var h = new ResendHarness();
            var task = h.Resender.RequestAsync(Key("MSG1"));

            // the PDO response (or anything consuming the cache entry) arrives first
            h.Cache.Remove("MSG1");
            h.Time.Advance(PlaceholderResender.SendDelay);

            Assert.That(await task.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(PlaceholderResender.Resolved));
            Assert.That(h.Sent, Is.Empty);
        }

        [Test]
        public async Task Request_WithoutAResponseForEightSeconds_DropsTheCacheEntry_AndAllowsANewRequest()
        {
            var h = new ResendHarness();
            await h.RequestAsync(Key("MSG1"));
            Assert.That(h.Cache.Contains("MSG1"), Is.True);

            h.Time.Advance(TimeSpan.FromMilliseconds(7999));
            Assert.That(h.Cache.Contains("MSG1"), Is.True);
            h.Time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.That(h.Cache.Contains("MSG1"), Is.False, "phone possibly offline");

            Assert.That(await h.RequestAsync(Key("MSG1")), Is.Not.Null);
            Assert.That(h.Sent, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task Request_Answered_IsNotDroppedTwice_AndTheTimeoutDoesNotTouchANewEntry()
        {
            var h = new ResendHarness();
            await h.RequestAsync(Key("MSG1"));
            h.Cache.Remove("MSG1"); // the PDO response consumed it

            h.Time.Advance(TimeSpan.FromSeconds(8));
            Assert.That(h.Cache.Contains("MSG1"), Is.False);
        }

        [Test]
        public async Task Request_WhenSendingFails_Propagates_AndTheEntryStaysUntilTheTimeout()
        {
            var h = new ResendHarness { };
            h.Send = _ => throw new InvalidOperationException("offline");

            var task = h.Resender.RequestAsync(Key("MSG1"));
            h.Time.Advance(PlaceholderResender.SendDelay);
            Assert.ThrowsAsync<InvalidOperationException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(10)));

            // upstream does not clean up on a failed send: the entry expires with the 8 s timer
            Assert.That(h.Cache.Contains("MSG1"), Is.True);
            h.Time.Advance(PlaceholderResender.ResponseTimeout);
            Assert.That(h.Cache.Contains("MSG1"), Is.False);
            await Task.CompletedTask;
        }

        [Test]
        public async Task Request_KeepsTheOriginalMessageMetadata()
        {
            var h = new ResendHarness();
            var data = new WebMessageInfo { Key = Key("MSG1"), PushName = "Alice", MessageTimestamp = 1234 };
            await h.RequestAsync(Key("MSG1"), data);

            Assert.That(h.Cache.TryGet("MSG1", out var cached), Is.True);
            Assert.That(cached!.PushName, Is.EqualTo("Alice"));
        }

        [Test]
        public async Task Cache_EntriesExpireAfterOneHour()
        {
            var time = new FakeTimeProvider(Start);
            var cache = new PlaceholderResendCache(time);
            cache.Set("A", null);

            time.Advance(TimeSpan.FromMinutes(59));
            Assert.That(cache.Contains("A"), Is.True);
            time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
            Assert.That(cache.Contains("A"), Is.False);
            Assert.That(cache.Count, Is.EqualTo(0));
            await Task.CompletedTask;
        }

        [Test]
        public async Task FetchMessageHistory_SendsTheHistorySyncRequest_AndReturnsThePeerMessageId()
        {
            var h = new ResendHarness();
            h.Send = _ => Task.FromResult("HIST-ID");

            var id = await h.Resender.FetchMessageHistoryAsync(25, Key("OLD", "123@g.us"), 99);

            Assert.That(id, Is.EqualTo("HIST-ID"));
            Assert.That(h.Sent[0].HistorySyncOnDemandRequest.OnDemandMsgCount, Is.EqualTo(25));
            Assert.That(h.Cache.Count, Is.EqualTo(0), "history requests do not use the placeholder cache");
        }

        // ------------------------------------------------------------ PDO response handling

        private static byte[] WebMessage(string id, string text, ulong? timestamp = null, string? pushName = null, string jid = "27123456789@s.whatsapp.net")
        {
            var wmi = new WebMessageInfo { Key = Key(id, jid), Message = new Message { Conversation = text } };
            if (timestamp != null) wmi.MessageTimestamp = timestamp.Value;
            if (pushName != null) wmi.PushName = pushName;
            return wmi.ToByteArray();
        }

        [Test]
        public void PdoResponse_WithoutCachedMetadata_UsesTheDecodedMessage()
        {
            var cache = new PlaceholderResendCache(new FakeTimeProvider(Start));
            var result = ProcessMessageUtil.PlaceholderResendResponse(WebMessage("M1", "hello", 500), cache);
            Assert.That(result.Message.Conversation, Is.EqualTo("hello"));
            Assert.That(result.MessageTimestamp, Is.EqualTo(500UL));

            // an entry stored without metadata (Baileys `true`) behaves the same, and is consumed
            cache.Set("M2", null);
            result = ProcessMessageUtil.PlaceholderResendResponse(WebMessage("M2", "again"), cache);
            Assert.That(result.Message.Conversation, Is.EqualTo("again"));
            Assert.That(cache.Contains("M2"), Is.False);
        }

        [Test]
        public void PdoResponse_WithCachedMetadata_KeepsItAndAppliesContentAndTimestamp()
        {
            var cache = new PlaceholderResendCache(new FakeTimeProvider(Start));
            var original = new WebMessageInfo
            {
                Key = Key("M1", "150641817182376@lid"),
                PushName = "Alice",
                MessageTimestamp = 100,
                Participant = "272855514276008@lid",
            };
            original.Key.RemoteJidAlt = "27123456789@s.whatsapp.net";
            cache.Set("M1", original);

            var result = ProcessMessageUtil.PlaceholderResendResponse(WebMessage("M1", "recovered", 777, jid: "27123456789@s.whatsapp.net"), cache);

            Assert.That(result.Key.RemoteJid, Is.EqualTo("150641817182376@lid"), "the LID details of the original key are kept");
            Assert.That(result.Key.RemoteJidAlt, Is.EqualTo("27123456789@s.whatsapp.net"));
            Assert.That(result.PushName, Is.EqualTo("Alice"));
            Assert.That(result.Participant, Is.EqualTo("272855514276008@lid"));
            Assert.That(result.Message.Conversation, Is.EqualTo("recovered"));
            Assert.That(result.MessageTimestamp, Is.EqualTo(777UL));
            Assert.That(cache.Contains("M1"), Is.False, "the entry is consumed");
        }

        [Test]
        public void PdoResponse_WithoutATimestamp_KeepsTheCachedOne()
        {
            var cache = new PlaceholderResendCache(new FakeTimeProvider(Start));
            cache.Set("M1", new WebMessageInfo { Key = Key("M1"), MessageTimestamp = 100 });

            var result = ProcessMessageUtil.PlaceholderResendResponse(WebMessage("M1", "x"), cache);

            Assert.That(result.MessageTimestamp, Is.EqualTo(100UL));
        }

        [Test]
        public void PdoResponse_DoesNotMutateTheCachedMessage()
        {
            var cache = new PlaceholderResendCache(new FakeTimeProvider(Start));
            var original = new WebMessageInfo { Key = Key("M1") };
            cache.Set("M1", original);

            ProcessMessageUtil.PlaceholderResendResponse(WebMessage("M1", "x"), cache);

            Assert.That(original.Message, Is.Null);
        }

        private sealed class SocketFixture : IDisposable
        {
            public WASocket Socket { get; }
            public List<MessageEventModel> Upserts { get; } = [];
            private readonly SocketConfig _config;
            private readonly IDisposable _tap;

            public SocketFixture()
            {
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MeId, LID = "9000000001:3@lid" };
                _config = new SocketConfig
                {
                    SessionName = "pdo-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = new InMemorySignalKeyStore() },
                    Logger = new DefaultLogger { Level = LogLevel.Fatal },
                    TransportFactory = () => new FakeTransport(),
                    TimeProvider = new FakeTimeProvider(Start),
                };
                Socket = new WASocket(_config);
                _tap = Socket.EV.OnSync(BaileysEvents.MessagesUpsert, Upserts.Add);
            }

            public Task Process(WebMessageInfo message)
                => ProcessMessageUtil.ProcessMessage(message, false, Socket.Creds, Socket.Keys, null!, Socket.EV, _config.Logger, null, Socket.PlaceholderResends);

            public void Dispose()
            {
                _tap.Dispose();
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(_config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static WebMessageInfo PdoResponseMessage(string stanzaId, params byte[][] resentMessages)
        {
            var response = new PeerDataOperationRequestResponseMessage
            {
                PeerDataOperationRequestType = PeerDataOperationRequestType.PlaceholderMessageResend,
                StanzaId = stanzaId,
            };
            foreach (var bytes in resentMessages)
            {
                response.PeerDataOperationResult.Add(new PeerDataOperationRequestResponseMessage.Types.PeerDataOperationResult
                {
                    PlaceholderMessageResendResponse = new PeerDataOperationRequestResponseMessage.Types.PeerDataOperationResult.Types.PlaceholderMessageResendResponse
                    {
                        WebMessageInfoBytes = ByteString.CopyFrom(bytes),
                    },
                });
            }

            return new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = MeId, FromMe = true, Id = "PEERMSG" },
                Message = new Message
                {
                    ProtocolMessage = new ProtocolMessage
                    {
                        Type = ProtocolMessage.Types.Type.PeerDataOperationRequestResponseMessage,
                        PeerDataOperationRequestResponseMessage = response,
                    },
                },
            };
        }

        [Test]
        public async Task ProcessMessage_PdoResponse_ReEmitsTheRecoveredMessage_AsANotifyUpsertWithTheRequestId()
        {
            using var f = new SocketFixture();
            f.Socket.PlaceholderResends.Set("M1", new WebMessageInfo { Key = Key("M1"), PushName = "Alice" });

            await f.Process(PdoResponseMessage("REQ-7", WebMessage("M1", "recovered", 42)));

            Assert.That(f.Upserts, Has.Count.EqualTo(1));
            var upsert = f.Upserts[0];
            Assert.That(upsert.Type, Is.EqualTo(MessageEventType.Notify));
            Assert.That(upsert.RequestId, Is.EqualTo("REQ-7"));
            Assert.That(upsert.Messages, Has.Length.EqualTo(1));
            Assert.That(upsert.Messages[0].Message.Conversation, Is.EqualTo("recovered"));
            Assert.That(upsert.Messages[0].PushName, Is.EqualTo("Alice"));
            Assert.That(f.Socket.PlaceholderResends.Contains("M1"), Is.False);
        }

        [Test]
        public async Task ProcessMessage_PdoResponse_WithSeveralResults_EmitsEachOne_AndSkipsEmptyAndBrokenOnes()
        {
            using var f = new SocketFixture();
            var message = PdoResponseMessage("REQ-8", WebMessage("A", "one"), [], [0xff, 0xff, 0xff], WebMessage("B", "two"));

            await f.Process(message);

            Assert.That(f.Upserts.SelectMany(u => u.Messages).Select(m => m.Message.Conversation), Is.EqualTo(new[] { "one", "two" }));
        }

        [Test]
        public async Task ProcessMessage_PdoResponse_WithoutPlaceholderResults_EmitsNothing()
        {
            using var f = new SocketFixture();
            await f.Process(PdoResponseMessage("REQ-9"));
            Assert.That(f.Upserts, Is.Empty);
        }

        // ------------------------------------------------------------ generic MEX query

        private static BinaryNode MexResponse(string json)
        {
            var result = new BinaryNode("result") { content = Encoding.UTF8.GetBytes(json) };
            return new BinaryNode("iq") { attrs = { ["type"] = "result" }, content = new[] { result } };
        }

        private static Func<BinaryNode, Task<BinaryNode>> Responding(string json, List<BinaryNode>? sent = null)
            => node => { sent?.Add(node); return Task.FromResult(MexResponse(json)); };

        [Test]
        public void MexQueryNode_IsAnIqGetToTheServer_WithTheVariablesAsJson()
        {
            var node = WMexUtil.BuildQueryNode(new Dictionary<string, object?> { ["input"] = new Dictionary<string, object?> { ["type"] = "INDIVIDUAL_NEW_CHAT_MSG" } }, QueryIds.MESSAGE_CAPPING_INFO, "tag.1");

            Assert.That(node.tag, Is.EqualTo("iq"));
            Assert.That(node.attrs, Is.EqualTo(new Dictionary<string, string> { ["id"] = "tag.1", ["type"] = "get", ["to"] = "@s.whatsapp.net", ["xmlns"] = "w:mex" }));
            var children = (BinaryNode[])node.content;
            Assert.That(children, Has.Length.EqualTo(1));
            Assert.That(children[0].tag, Is.EqualTo("query"));
            Assert.That(children[0].attrs, Is.EqualTo(new Dictionary<string, string> { ["query_id"] = "24503548349331633" }));
            Assert.That(Encoding.UTF8.GetString((byte[])children[0].content), Is.EqualTo("{\"variables\":{\"input\":{\"type\":\"INDIVIDUAL_NEW_CHAT_MSG\"}}}"));
        }

        [Test]
        public void MexQueryNode_WithoutVariables_SendsAnEmptyObject()
        {
            var node = WMexUtil.BuildQueryNode(null, QueryIds.REACHOUT_TIMELOCK, "t");
            Assert.That(Encoding.UTF8.GetString((byte[])((BinaryNode[])node.content)[0].content), Is.EqualTo("{\"variables\":{}}"));
        }

        [Test]
        public async Task ExecuteWMexQuery_SendsTheQuery_AndReturnsTheDataOfThePath()
        {
            var sent = new List<BinaryNode>();
            var result = await WMexUtil.ExecuteWMexQuery<JsonElement>(
                new Dictionary<string, object?>(), QueryIds.REACHOUT_TIMELOCK, XWAPaths.xwa2_fetch_account_reachout_timelock,
                Responding("{\"data\":{\"xwa2_fetch_account_reachout_timelock\":{\"is_active\":true,\"enforcement_type\":\"BIZ_QUALITY\"}}}", sent),
                () => "tag.9");

            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(sent[0].attrs["id"], Is.EqualTo("tag.9"));
            Assert.That(result.GetProperty("is_active").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("enforcement_type").GetString(), Is.EqualTo("BIZ_QUALITY"));
        }

        [Test]
        public async Task ExecuteWMexQuery_WithAnEmptyPath_ReturnsTheWholeData()
        {
            var result = await WMexUtil.ExecuteWMexQuery<JsonElement>(null, "1", "", Responding("{\"data\":{\"a\":1}}"), () => "t");
            Assert.That(result.GetProperty("a").GetInt32(), Is.EqualTo(1));
        }

        [Test]
        public async Task ExecuteWMexQuery_DeserializesTheTypedResult()
        {
            var result = await WMexUtil.ExecuteWMexQuery<NewChatMessageCapInfo>(
                null, QueryIds.MESSAGE_CAPPING_INFO, XWAPaths.xwa2_message_capping_info,
                Responding("{\"data\":{\"xwa2_message_capping_info\":{\"total_quota\":10,\"used_quota\":3,\"capping_status\":\"FIRST_WARNING\"}}}"), () => "t");

            Assert.That(result!.TotalQuota, Is.EqualTo(10));
            Assert.That(result.UsedQuota, Is.EqualTo(3));
            Assert.That(result.CappingStatus, Is.EqualTo(NewChatMessageCappingStatusType.FIRST_WARNING));
        }

        [Test]
        public async Task ExecuteWMexQuery_ANullResultIsAValidResponse()
        {
            var result = await WMexUtil.ExecuteWMexQuery<NewChatMessageCapInfo>(null, "1", "xwa2_x", Responding("{\"data\":{\"xwa2_x\":null}}"), () => "t");
            Assert.That(result, Is.Null);
        }

        [Test]
        public void ExecuteWMexQuery_GraphQlErrors_FailWithTheMessagesAndTheErrorCode()
        {
            var ex = Assert.ThrowsAsync<Boom>(() => WMexUtil.ExecuteWMexQuery<JsonElement>(null, "1", "xwa2_x",
                Responding("{\"errors\":[{\"message\":\"bad\",\"extensions\":{\"error_code\":429}},{\"message\":\"worse\"},{}],\"data\":{\"xwa2_x\":{}}}"), () => "t"));

            Assert.That(ex!.Message, Is.EqualTo("GraphQL server error: bad, worse, Unknown error"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(429));
            Assert.That(((JsonElement)ex.Data.Payload!).GetProperty("message").GetString(), Is.EqualTo("bad"));
        }

        [TestCase("{\"errors\":[{\"message\":\"x\"}]}", 400)]
        [TestCase("{\"errors\":[{\"message\":\"x\",\"extensions\":{\"error_code\":\"503\"}}]}", 503)]
        [TestCase("{\"errors\":[{\"message\":\"x\",\"extensions\":{\"error_code\":0}}]}", 400)]
        public void ExecuteWMexQuery_GraphQlErrors_StatusCodeDefaultsTo400(string json, int expected)
        {
            var ex = Assert.ThrowsAsync<Boom>(() => WMexUtil.ExecuteWMexQuery<JsonElement>(null, "1", "xwa2_x", Responding(json), () => "t"));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(expected));
        }

        [Test]
        public void ExecuteWMexQuery_AnEmptyErrorsArray_IsNotAnError()
        {
            Assert.DoesNotThrowAsync(() => WMexUtil.ExecuteWMexQuery<JsonElement>(null, "1", "xwa2_x", Responding("{\"errors\":[],\"data\":{\"xwa2_x\":{}}}"), () => "t"));
        }

        [TestCase("{\"data\":{}}")]
        [TestCase("{}")]
        [TestCase("{\"data\":null}")]
        public void ExecuteWMexQuery_MissingData_FailsWith400AndTheAction(string json)
        {
            var ex = Assert.ThrowsAsync<Boom>(() => WMexUtil.ExecuteWMexQuery<JsonElement>(null, "1", XWAPaths.xwa2_fetch_account_reachout_timelock, Responding(json), () => "t"));
            Assert.That(ex!.Message, Is.EqualTo("Failed to fetch account reachout timelock, unexpected response structure."));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
            Assert.That(ex.Data.Payload, Is.InstanceOf<BinaryNode>());
        }

        [Test]
        public void ExecuteWMexQuery_WithoutAResultNode_Fails_AndAPathWithoutPrefixIsDescribedAsIs()
        {
            var ex = Assert.ThrowsAsync<Boom>(() => WMexUtil.ExecuteWMexQuery<JsonElement>(null, "1", "some_path", _ => Task.FromResult(new BinaryNode("iq")), () => "t"));
            Assert.That(ex!.Message, Is.EqualTo("Failed to some path, unexpected response structure."));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
        }

        [Test]
        public void ExecuteWMexQuery_TheQueryFailure_Propagates()
        {
            var boom = new Boom("closed", BaileysCSharp.Core.Events.DisconnectReason.ConnectionClosed);
            var ex = Assert.ThrowsAsync<Boom>(() => WMexUtil.ExecuteWMexQuery<JsonElement>(null, "1", "x", _ => throw boom, () => "t"));
            Assert.That(ex, Is.SameAs(boom));
        }

        [Test]
        public void ExecuteWMexQuery_MalformedJson_Throws()
        {
            Assert.CatchAsync<JsonException>(() => WMexUtil.ExecuteWMexQuery<JsonElement>(null, "1", "x", Responding("not json"), () => "t"));
        }

        [Test]
        public void ReachoutTimelockFetchResult_MapsLikeUpstream()
        {
            var active = ReachoutTimelockFetchResult.ToState(JsonSerializer.Deserialize<ReachoutTimelockFetchResult>(
                "{\"is_active\":true,\"time_enforcement_ends\":\"1800000100\",\"enforcement_type\":\"BIZ_QUALITY\"}"));
            Assert.That(active.IsActive, Is.True);
            Assert.That(active.TimeEnforcementEnds, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1_800_000_100)));
            Assert.That(active.EnforcementType, Is.EqualTo("BIZ_QUALITY"));

            var none = ReachoutTimelockFetchResult.ToState(JsonSerializer.Deserialize<ReachoutTimelockFetchResult>("{\"time_enforcement_ends\":\"0\"}"));
            Assert.That(none.IsActive, Is.False);
            Assert.That(none.TimeEnforcementEnds, Is.Null);
            Assert.That(none.EnforcementType, Is.EqualTo(ReachoutTimelockEnforcementType.DEFAULT));

            Assert.That(ReachoutTimelockFetchResult.ToState(null).IsActive, Is.False);
        }

        [Test]
        public async Task FetchAccountReachoutTimelock_OnAnUnconnectedSocket_FailsLikeAnyQuery()
        {
            using var f = new SocketFixture();
            Assert.CatchAsync<Boom>(async () => await f.Socket.FetchAccountReachoutTimelock().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.CatchAsync<Boom>(async () => await f.Socket.FetchNewChatMessageCap().WaitAsync(TimeSpan.FromSeconds(10)));
            await Task.CompletedTask;
        }

        // ------------------------------------------------------------ mex notification dispatch

        private sealed class MexHarness : IDisposable
        {
            public FakeTimeProvider Time = new(Start);
            public EventEmitter Ev;
            public MexNotificationHandler Handler;
            public List<ConnectionUpdate> Connection = [];
            public List<MessageCappingUpdate> Capping = [];
            public List<NewsletterSettingsUpdate> Settings = [];
            public List<NewsletterParticipantsUpdate> Participants = [];
            public List<LidMapping> LidUpdates = [];
            public List<IReadOnlyList<LidMapping>> Stored = [];
            private readonly List<IDisposable> _taps = [];

            public MexHarness()
            {
                Ev = new EventEmitter(Log, Time);
                Handler = new MexNotificationHandler(Ev, Log, Time, m => { Stored.Add(m); return Task.CompletedTask; });
                _taps.Add(Ev.OnSync(BaileysEvents.ConnectionUpdate, Connection.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.MessageCappingUpdate, Capping.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.NewsletterSettingsUpdate, Settings.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.NewsletterParticipantsUpdate, Participants.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.LidMappingUpdate, LidUpdates.Add));
            }

            public int EventCount => Connection.Count + Capping.Count + Settings.Count + Participants.Count + LidUpdates.Count;

            public void Dispose()
            {
                foreach (var tap in _taps) tap.Dispose();
                Ev.Dispose();
            }
        }

        private static BinaryNode MexNotification(string? opName, string json, string from = "s.whatsapp.net")
        {
            var update = new BinaryNode("update") { content = Encoding.UTF8.GetBytes(json) };
            if (opName != null) update.attrs["op_name"] = opName;
            return new BinaryNode("notification") { attrs = { ["type"] = "mex", ["from"] = from, ["id"] = "N1" }, content = new[] { update } };
        }

        [Test]
        public async Task Mex_ReachoutTimelockSet_EmitsTheRestriction()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("NotificationUserReachoutTimelockUpdate",
                "{\"data\":{\"xwa2_notify_account_reachout_timelock\":{\"is_active\":true,\"time_enforcement_ends\":\"1800003600\",\"enforcement_type\":\"BIZ_COMMERCE_VIOLATION_GAMBLING\"}}}"));

            Assert.That(h.Connection, Has.Count.EqualTo(1));
            var state = h.Connection[0].ReachoutTimeLock!;
            Assert.That(state.IsActive, Is.True);
            Assert.That(state.TimeEnforcementEnds, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1_800_003_600)));
            Assert.That(state.EnforcementType, Is.EqualTo(ReachoutTimelockEnforcementType.BIZ_COMMERCE_VIOLATION_GAMBLING));
        }

        [Test]
        public async Task Mex_ReachoutTimelockSet_WithoutAnEnd_DefaultsToNowPlusSixtySeconds_AndAnUnknownTypeToDefault()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("NotificationUserReachoutTimelockUpdate",
                "{\"data\":{\"xwa2_notify_account_reachout_timelock\":{\"is_active\":true,\"enforcement_type\":\"SOMETHING_NEW\"}}}"));

            var state = h.Connection.Single().ReachoutTimeLock!;
            Assert.That(state.TimeEnforcementEnds, Is.EqualTo(Start + TimeSpan.FromSeconds(60)));
            Assert.That(state.EnforcementType, Is.EqualTo(ReachoutTimelockEnforcementType.DEFAULT));
        }

        [Test]
        public async Task Mex_ReachoutTimelockLifted_EmitsAnInactiveStateWithoutAnEnd()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("NotificationUserReachoutTimelockUpdate",
                "{\"data\":{\"xwa2_notify_account_reachout_timelock\":{\"is_active\":false,\"time_enforcement_ends\":\"1800003600\"}}}"));

            var state = h.Connection.Single().ReachoutTimeLock!;
            Assert.That(state.IsActive, Is.False);
            Assert.That(state.TimeEnforcementEnds, Is.Null);
            Assert.That(state.EnforcementType, Is.EqualTo(ReachoutTimelockEnforcementType.DEFAULT));
        }

        [Test]
        public async Task Mex_ReachoutTimelock_WithoutPayload_EmitsNothing()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("NotificationUserReachoutTimelockUpdate", "{\"data\":{}}"));
            Assert.That(h.EventCount, Is.EqualTo(0));
        }

        [Test]
        public async Task Mex_MessageCapping_EmitsTheCapInfo()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("MessageCappingInfoNotification",
                "{\"data\":{\"xwa2_notify_new_chat_messages_capping_info_update\":{\"total_quota\":100,\"used_quota\":98,\"cycle_start_timestamp\":\"1\",\"cycle_end_timestamp\":\"2\",\"server_sent_timestamp\":\"3\",\"ote_status\":\"ELIGIBLE\",\"mv_status\":\"NOT_ACTIVE\",\"capping_status\":\"SECOND_WARNING\"}}}"));

            var info = h.Capping.Single().Info;
            Assert.That(info.TotalQuota, Is.EqualTo(100));
            Assert.That(info.UsedQuota, Is.EqualTo(98));
            Assert.That(info.CycleStartTimestamp, Is.EqualTo("1"));
            Assert.That(info.OteStatus, Is.EqualTo(NewChatMessageCappingOTEStatusType.ELIGIBLE));
            Assert.That(info.MvStatus, Is.EqualTo(NewChatMessageCappingMVStatusType.NOT_ACTIVE));
            Assert.That(info.CappingStatus, Is.EqualTo(NewChatMessageCappingStatusType.SECOND_WARNING));
        }

        [Test]
        public async Task Mex_MessageCapping_WithoutPayload_EmitsNothing()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("MessageCappingInfoNotification", "{\"data\":{}}"));
            Assert.That(h.EventCount, Is.EqualTo(0));
        }

        [TestCase("{\"errors\":[{\"message\":\"x\"}],\"data\":{\"xwa2_notify_account_reachout_timelock\":{\"is_active\":true}}}")]
        [TestCase("{\"data\":null}")]
        [TestCase("{}")]
        [TestCase("not json")]
        public async Task Mex_ErrorsNullDataOrBrokenJson_AreDropped(string json)
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("NotificationUserReachoutTimelockUpdate", json));
            Assert.That(h.EventCount, Is.EqualTo(0));
        }

        [Test]
        public async Task Mex_UnknownOperation_IsIgnored()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("SomethingElse", "{\"data\":{\"a\":1}}"));
            Assert.That(h.EventCount, Is.EqualTo(0));
        }

        [Test]
        public async Task Mex_NewsletterOperationOfAnUpdateNode_IsHandledAsLegacyNewsletterNotification()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("NotificationNewsletterUpdate",
                "{\"data\":{},\"operation\":\"NotificationNewsletterUpdate\",\"updates\":[{\"jid\":\"120363@newsletter\",\"settings\":{\"reaction_codes\":{\"value\":\"ALL\"}}}]}"));

            var update = h.Settings.Single();
            Assert.That(update.Id, Is.EqualTo("120363@newsletter"));
            Assert.That(((JsonElement)update.Update!).GetProperty("reaction_codes").GetProperty("value").GetString(), Is.EqualTo("ALL"));
        }

        [Test]
        public async Task Mex_UpdateWithoutOpName_FallsBackToTheLegacyHandler()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification(null,
                "{\"operation\":\"NotificationNewsletterAdminPromote\",\"updates\":[{\"jid\":\"120363@newsletter\",\"user\":\"27123456789@s.whatsapp.net\"}]}", from: "120363@newsletter"));

            var promote = h.Participants.Single();
            Assert.That(promote, Is.EqualTo(new NewsletterParticipantsUpdate("120363@newsletter", "120363@newsletter", "27123456789@s.whatsapp.net", "ADMIN", "promote")));
        }

        [Test]
        public async Task Mex_LegacyMexChild_AdminPromote_AndSettingsWithoutContent_AreSkipped()
        {
            using var h = new MexHarness();
            var mex = new BinaryNode("mex") { content = Encoding.UTF8.GetBytes(
                "{\"operation\":\"NotificationNewsletterAdminPromote\",\"updates\":[{\"jid\":\"a@newsletter\",\"user\":\"u@s.whatsapp.net\"},{\"jid\":\"b@newsletter\"},{\"user\":\"c@s.whatsapp.net\"}]}") };
            var node = new BinaryNode("notification") { attrs = { ["type"] = "mex", ["from"] = "s.whatsapp.net" }, content = new[] { mex } };

            await h.Handler.HandleAsync(node);

            Assert.That(h.Participants.Select(p => p.Id), Is.EqualTo(new[] { "a@newsletter" }), "updates without jid or user are ignored");

            var empty = new BinaryNode("mex") { content = Encoding.UTF8.GetBytes(
                "{\"operation\":\"NotificationNewsletterUpdate\",\"updates\":[{\"jid\":\"a@newsletter\",\"settings\":{}},{\"jid\":\"b@newsletter\"}]}") };
            await h.Handler.HandleAsync(new BinaryNode("notification") { attrs = { ["type"] = "mex" }, content = new[] { empty } });
            Assert.That(h.Settings, Is.Empty);
        }

        [Test]
        public async Task Mex_LinkedProfiles_EmitsAndStoresTheLidMappings()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification("NotificationLinkedProfilesUpdates",
                "{\"data\":{\"xwa2_notify_linked_profiles\":{\"jid\":\"150641817182376@lid\",\"added_profiles\":[\"27123456789@s.whatsapp.net\",{\"pn\":\"27999@s.whatsapp.net\"},{\"jid\":\"27888@s.whatsapp.net\"},{\"x\":1}]}}}"));

            var expected = new[]
            {
                new LidMapping("27123456789@s.whatsapp.net", "150641817182376@lid"),
                new LidMapping("27999@s.whatsapp.net", "150641817182376@lid"),
                new LidMapping("27888@s.whatsapp.net", "150641817182376@lid"),
            };
            Assert.That(h.LidUpdates, Is.EqualTo(expected));
            Assert.That(h.Stored, Has.Count.EqualTo(1));
            Assert.That(h.Stored[0], Is.EqualTo(expected));
        }

        [Test]
        public async Task Mex_LegacyNotification_WithoutOperationOrUpdates_OrWithArrayContent_IsDropped()
        {
            using var h = new MexHarness();
            await h.Handler.HandleAsync(MexNotification(null, "{\"updates\":[{\"jid\":\"a@newsletter\"}]}"));
            await h.Handler.HandleAsync(MexNotification(null, "{\"operation\":\"NotificationNewsletterUpdate\"}"));
            await h.Handler.HandleAsync(new BinaryNode("notification") { attrs = { ["type"] = "mex" } });
            var nested = new BinaryNode("mex") { content = new[] { new BinaryNode("x") } };
            await h.Handler.HandleAsync(new BinaryNode("notification") { attrs = { ["type"] = "mex" }, content = new[] { nested } });

            Assert.That(h.EventCount, Is.EqualTo(0));
            Assert.That(h.Stored, Is.Empty);
        }

        // ------------------------------------------------------------ constants

        [Test]
        public void MexIds_MatchUpstream()
        {
            Assert.That(QueryIds.REACHOUT_TIMELOCK, Is.EqualTo("23983697327930364"));
            Assert.That(QueryIds.MESSAGE_CAPPING_INFO, Is.EqualTo("24503548349331633"));
            Assert.That(XWAPaths.xwa2_fetch_account_reachout_timelock, Is.EqualTo("xwa2_fetch_account_reachout_timelock"));
            Assert.That(XWAPaths.xwa2_message_capping_info, Is.EqualTo("xwa2_message_capping_info"));
            Assert.That(XWAPaths.xwa2_newsletter_metadata, Is.EqualTo("xwa2_newsletter"));
        }

        [Test]
        public void EnforcementTypes_AreValidated()
        {
            Assert.That(ReachoutTimelockEnforcementType.IsValid("WEB_COMPANION_ONLY"), Is.True);
            Assert.That(ReachoutTimelockEnforcementType.IsValid("DEFAULT"), Is.True);
            Assert.That(ReachoutTimelockEnforcementType.IsValid("nope"), Is.False);
            Assert.That(ReachoutTimelockEnforcementType.IsValid(null), Is.False);
        }
    }
}
