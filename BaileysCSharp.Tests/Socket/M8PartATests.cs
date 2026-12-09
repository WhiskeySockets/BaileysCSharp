using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Proto;
using System.Collections.Concurrent;
using System.Text;
using static BaileysCSharp.Core.WABinary.Constants;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M8 part A: stream-error mapping, offline catch-up loop, pre-key refill like WA Web, companion_reg_refresh, requestPairingCode as an RPC,
    /// frame handler isolation and the Noise certificate chain. The socket tests run the real socket over a <see cref="FakeTransport"/> with a
    /// <see cref="FakeWaServer"/> that performs the server side of the Noise handshake.
    /// </summary>
    public class M8PartATests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        // ------------------------------------------------------------------ rig

        private sealed class TestSocket : WASocket
        {
            public TestSocket(SocketConfig config) : base(config) { }
            public void Register(string key, Func<BinaryNode, Task<bool>> handler) => events[key] = handler;
        }

        private sealed class Rig : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public FakeWaServer Server { get; }
            public FakeTimeProvider Time { get; } = new();
            public TestSocket Socket { get; }
            public ConcurrentQueue<ConnectionUpdate> Updates { get; } = new();
            private readonly SocketConfig config;

            public Rig(bool wrongRoot = false, bool fakeTime = false)
            {
                Server = new FakeWaServer(Transport);
                config = new SocketConfig
                {
                    SessionName = "m8a-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = AuthenticationUtils.InitAuthCreds(), Keys = new InMemorySignalKeyStore() },
                    Logger = Quiet,
                    TransportFactory = () => Transport,
                    NoiseCertificateRoot = wrongRoot ? new NoiseCertificateRoot { PublicKey = CryptoUtils.GenerateKeyPair().Public } : Server.Root,
                };
                if (fakeTime) config.TimeProvider = Time;
                Socket = new TestSocket(config);
                Socket.Ev.On(BaileysEvents.ConnectionUpdate, u => Updates.Enqueue(u));
            }

            public async Task ConnectAsync(byte[]? chain = null)
            {
                var connect = Socket.ConnectAsync();
                var handshake = Server.HandshakeAsync(chain);
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
            }

            public void WaitUntil(Func<bool> condition, string what) =>
                Assert.That(SpinWait.SpinUntil(condition, Wait), Is.True, $"timed out waiting for {what}");

            public ConnectionUpdate WaitForClose()
            {
                WaitUntil(() => Updates.Any(u => u.Connection == WAConnectionState.Close), "close");
                return Updates.First(u => u.Connection == WAConnectionState.Close);
            }

            public void Dispose()
            {
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static BinaryNode Node(string tag, Dictionary<string, string>? attrs = null, params BinaryNode[] children)
        {
            var node = new BinaryNode(tag);
            if (attrs != null) foreach (var kv in attrs) node.attrs[kv.Key] = kv.Value;
            if (children.Length > 0) node.content = children;
            return node;
        }

        // ------------------------------------------------------------------ 1. stream error mapping

        private static BinaryNode StreamError(string? code, params BinaryNode[] children)
            => Node("stream:error", code == null ? null : new() { ["code"] = code }, children);

        private static BinaryNode Child(string tag, string? type = null)
            => Node(tag, type == null ? null : new() { ["type"] = type });

        [TestCase(null, "conflict", "replaced", 440, "conflict")]
        [TestCase(null, "conflict", "device_removed", 401, "conflict")]
        [TestCase(null, "conflict", "something_new", 401, "conflict")]
        [TestCase(null, "conflict", null, 401, "conflict")]
        [TestCase("401", "conflict", "device_removed", 401, "conflict")]
        [TestCase("500", "conflict", "device_removed", 401, "conflict")]
        [TestCase("500", "conflict", "replaced", 440, "conflict")]
        [TestCase(null, "ack", null, 408, "ack")]
        [TestCase(null, "xml-not-well-formed", null, 408, "xml-not-well-formed")]
        [TestCase(null, "see-other-host", null, 408, "see-other-host")]
        [TestCase(null, null, null, 408, "unknown")]
        [TestCase("516", null, null, 401, "unknown")]
        [TestCase("515", null, null, 515, "restart required")]
        [TestCase("500", null, null, 500, "unknown")]
        [TestCase("503", null, null, 503, "unknown")]
        [TestCase("440", null, null, 440, "unknown")]
        [TestCase("500", "ack", null, 500, "ack")]
        public void StreamError_FollowsWaWeb(string? code, string? child, string? type, int expectedStatus, string expectedReason)
        {
            var node = child == null ? StreamError(code) : StreamError(code, Child(child, type));
            var (reason, status) = BaseSocket.GetErrorCodeFromStreamError(node);
            Assert.That(status, Is.EqualTo(expectedStatus));
            Assert.That(reason, Is.EqualTo(expectedReason));
        }

        [Test]
        public void StreamError_ConflictAfterAnotherChildStillWins()
        {
            Assert.That(BaseSocket.GetErrorCodeFromStreamError(StreamError("500", Child("ack"), Child("conflict", "replaced"))), Is.EqualTo(("conflict", 440)));
            Assert.That(BaseSocket.GetErrorCodeFromStreamError(StreamError(null, Child("ack"), Child("conflict", "device_removed"))), Is.EqualTo(("conflict", 401)));
        }

        [Test]
        public async Task StreamError_EndsTheConnectionWithTheMappedStatus()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();

            rig.Server.Send(StreamError(null, Child("conflict", "replaced")));

            var close = rig.WaitForClose();
            var boom = (Boom)close.LastDisconnect!.Error!;
            Assert.That(boom.Data.StatusCode, Is.EqualTo(440));
            Assert.That(boom.Message, Is.EqualTo("Stream Errored (conflict)"));
        }

        // ------------------------------------------------------------------ 2. offline catch-up

        private sealed class OfflineFixture
        {
            public FakeTimeProvider Time { get; } = new();
            public List<BinaryNode> Sent { get; } = new();
            public Func<BinaryNode, Task> Send { get; set; }
            public bool Open { get; set; } = true;
            public OfflineBatchRequester Requester { get; }

            public OfflineFixture()
            {
                Send = node => { lock (Sent) Sent.Add(node); return Task.CompletedTask; };
                Requester = new OfflineBatchRequester(n => Send(n), () => Open, Time, Quiet);
            }

            public int Requests { get { lock (Sent) return Sent.Count; } }
            public static BinaryNode Offline() => Node("notification", new() { ["offline"] = "0", ["id"] = "x" });
        }

        [Test]
        public async Task Offline_RequestsTheFirstBatchOnPreview_WithCount100()
        {
            var f = new OfflineFixture();
            await f.Requester.StartAsync();

            Assert.That(f.Requests, Is.EqualTo(1));
            var request = f.Sent[0];
            Assert.That(request.tag, Is.EqualTo("ib"));
            var batch = ((BinaryNode[])request.content!).Single();
            Assert.That(batch.tag, Is.EqualTo("offline_batch"));
            Assert.That(batch.attrs["count"], Is.EqualTo("100"));
            Assert.That(OfflineBatchRequester.DebounceMs, Is.EqualTo(100));
        }

        [Test]
        public async Task Offline_RequestsTheNextBatchOnlyAfterAQuietPeriod()
        {
            var f = new OfflineFixture();
            await f.Requester.StartAsync();

            f.Requester.NoteStanza(OfflineFixture.Offline());
            f.Time.Advance(TimeSpan.FromMilliseconds(99));
            Assert.That(f.Requests, Is.EqualTo(1));

            // another stanza inside the quiet period restarts it
            f.Requester.NoteStanza(OfflineFixture.Offline());
            f.Time.Advance(TimeSpan.FromMilliseconds(99));
            Assert.That(f.Requests, Is.EqualTo(1));

            f.Time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.That(f.Requests, Is.EqualTo(2));

            // the loop goes on with the next batch
            f.Requester.NoteStanza(OfflineFixture.Offline());
            f.Time.Advance(TimeSpan.FromMilliseconds(100));
            Assert.That(f.Requests, Is.EqualTo(3));

            // nothing arrives: nothing is requested
            f.Time.Advance(TimeSpan.FromSeconds(5));
            Assert.That(f.Requests, Is.EqualTo(3));
        }

        [Test]
        public async Task Offline_StanzasWithoutTheOfflineAttribute_AreNotCounted()
        {
            var f = new OfflineFixture();
            await f.Requester.StartAsync();

            f.Requester.NoteStanza(Node("notification", new() { ["id"] = "live" }));
            f.Time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(f.Requests, Is.EqualTo(1));
        }

        [Test]
        public void Offline_StanzasBeforeThePreviewAreIgnored()
        {
            var f = new OfflineFixture();
            f.Requester.NoteStanza(OfflineFixture.Offline());
            f.Time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(f.Requests, Is.EqualTo(0));
        }

        [Test]
        public async Task Offline_StopsAtTheEndMarker()
        {
            var f = new OfflineFixture();
            await f.Requester.StartAsync();
            f.Requester.NoteStanza(OfflineFixture.Offline());
            f.Requester.Stop();

            f.Time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(f.Requests, Is.EqualTo(1));
            Assert.That(f.Requester.IsActive, Is.False);

            // stanzas flagged offline after the end do not restart the catch-up
            f.Requester.NoteStanza(OfflineFixture.Offline());
            f.Time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(f.Requests, Is.EqualTo(1));
        }

        [Test]
        public async Task Offline_RetriesAFailedRequestAfterTheDebounce()
        {
            var f = new OfflineFixture();
            var failures = 1;
            f.Send = node =>
            {
                if (failures-- > 0) return Task.FromException(new IOException("write failed"));
                lock (f.Sent) f.Sent.Add(node);
                return Task.CompletedTask;
            };

            await f.Requester.StartAsync();
            Assert.That(f.Requests, Is.EqualTo(0));

            f.Time.Advance(TimeSpan.FromMilliseconds(99));
            Assert.That(f.Requests, Is.EqualTo(0));
            f.Time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.That(f.Requests, Is.EqualTo(1));
        }

        [Test]
        public async Task Offline_DoesNotRetryOnAClosedSocketOrAfterStop()
        {
            var closed = new OfflineFixture { Open = false };
            closed.Send = _ => Task.FromException(new IOException("closed"));
            await closed.Requester.StartAsync();
            closed.Time.Advance(TimeSpan.FromSeconds(5));
            Assert.That(closed.Requests, Is.EqualTo(0));

            var stopped = new OfflineFixture();
            var attempts = 0;
            stopped.Send = _ => { attempts++; return Task.FromException(new IOException("x")); };
            await stopped.Requester.StartAsync();
            stopped.Requester.Stop();
            stopped.Time.Advance(TimeSpan.FromSeconds(5));
            Assert.That(attempts, Is.EqualTo(1));
        }

        [Test]
        public async Task Offline_AnotherPreviewRestartsTheLoop()
        {
            var f = new OfflineFixture();
            await f.Requester.StartAsync();
            f.Requester.Stop();
            await f.Requester.StartAsync();
            Assert.That(f.Requests, Is.EqualTo(2));
            Assert.That(f.Requester.IsActive, Is.True);
        }

        [Test]
        public async Task Offline_EndToEnd_KeepsRequestingUntilTheEndMarker()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();

            rig.Server.Send(Node("ib", new() { ["from"] = S_WHATSAPP_NET }, Node("offline_preview", new() { ["count"] = "250" })));
            rig.Server.WaitFor(FakeWaServer.IsOfflineBatch, "the first offline_batch");

            // a batch arrives (stanzas without a handler), then goes quiet: the next batch is requested
            for (var i = 0; i < 3; i++) rig.Server.Send(Node("unhandled-test", new() { ["offline"] = "0", ["id"] = "o" + i }));
            rig.WaitUntil(() => rig.Server.Count(FakeWaServer.IsOfflineBatch) >= 2, "the second offline_batch");

            // the end marker stops the loop
            rig.Server.Send(Node("ib", new() { ["from"] = S_WHATSAPP_NET }, Node("offline", new() { ["count"] = "3" })));
            rig.WaitUntil(() => rig.Updates.Any(u => u.ReceivedPendingNotifications == true), "the end of the offline sync");
            var before = rig.Server.Count(FakeWaServer.IsOfflineBatch);
            rig.Server.Send(Node("unhandled-test", new() { ["offline"] = "0", ["id"] = "late" }));
            await Task.Delay(500);
            Assert.That(rig.Server.Count(FakeWaServer.IsOfflineBatch), Is.EqualTo(before));
        }

        // ------------------------------------------------------------------ 3. pre-keys like WA Web

        [Test]
        public async Task PreKeyLow_WithCount_UploadsTheFullBatch_DetachedFromTheAck()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();

            rig.Server.Send(Node("notification", new() { ["type"] = "encrypt", ["from"] = S_WHATSAPP_NET, ["id"] = "pk1" },
                Node("count", new() { ["value"] = "4" })));

            // the ack must not wait for the upload: the server has not answered it yet
            var ack = rig.Server.WaitFor(n => n.tag == "ack" && n.attrs.GetValueOrDefault("id") == "pk1", "the notification ack");
            Assert.That(ack.attrs.ContainsKey("from"), Is.False, "notification acks do not carry our id");
            var upload = rig.Server.WaitFor(IsUpload, "the pre-key upload");
            Assert.That(KeyCount(upload), Is.EqualTo(812));

            rig.Server.Send(Node("iq", new() { ["id"] = upload.attrs["id"], ["type"] = "result", ["from"] = S_WHATSAPP_NET }));
            rig.WaitUntil(() => rig.Socket.Creds!.FirstUnuploadedPreKeyId == 813, "the commit of the uploaded keys");
            Assert.That(rig.Socket.Creds!.NextPreKeyId, Is.EqualTo(813));
        }

        [Test]
        public async Task PreKeyLow_UploadsEvenWhenTheCountIsAboveTheMinimum()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();

            rig.Server.Send(Node("notification", new() { ["type"] = "encrypt", ["from"] = S_WHATSAPP_NET, ["id"] = "pk2" },
                Node("count", new() { ["value"] = "400" })));

            Assert.That(KeyCount(rig.Server.WaitFor(IsUpload, "the pre-key upload")), Is.EqualTo(812));
        }

        [Test]
        public async Task PreKeyLow_WithoutCount_DoesNothing()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();

            rig.Server.Send(Node("notification", new() { ["type"] = "encrypt", ["from"] = S_WHATSAPP_NET, ["id"] = "pk3" }));
            rig.Server.WaitFor(n => n.tag == "ack" && n.attrs.GetValueOrDefault("id") == "pk3", "the notification ack");
            await Task.Delay(200);

            Assert.That(rig.Server.Received.Any(IsUpload), Is.False);
        }

        private static bool IsUpload(BinaryNode n) => n.tag == "iq" && n.attrs.GetValueOrDefault("xmlns") == "encrypt" && n.attrs.GetValueOrDefault("type") == "set"
            && n.content is BinaryNode[] c && c.Any(x => x.tag == "list");
        private static int KeyCount(BinaryNode upload) => ((BinaryNode[])upload.content!).Single(x => x.tag == "list").content is BinaryNode[] k ? k.Length : 0;

        // ------------------------------------------------------------------ 5. companion_reg_refresh

        private static BinaryNode PairDevice(params string[] refs) => Node("iq", new() { ["type"] = "set", ["id"] = "pd1", ["from"] = S_WHATSAPP_NET },
            Node("pair-device", null, refs.Select(r => new BinaryNode("ref") { content = Encoding.UTF8.GetBytes(r) }).ToArray()));

        private static BinaryNode RegRefresh(string childTag, string id) => Node("notification",
            new() { ["type"] = "companion_reg_refresh", ["from"] = S_WHATSAPP_NET, ["id"] = id }, Node(childTag));

        [TestCase("companion_reg_refresh")]
        [TestCase("pair-device-rotate-qr")]
        public async Task CompanionRegRefresh_RotatesTheAdvSecret_AndRendersTheSameRefAgain(string childTag)
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var creds = rig.Socket.Creds!;
            var oldSecret = creds.AdvSecretKey;

            rig.Server.Send(PairDevice("REF-1", "REF-2"));
            rig.WaitUntil(() => rig.Updates.Count(u => u.Qr != null) == 1, "the first QR");
            Assert.That(rig.Updates.First(u => u.Qr != null).Qr, Does.StartWith("REF-1,").And.EndWith("," + oldSecret));

            rig.Server.Send(RegRefresh(childTag, "r1"));

            rig.WaitUntil(() => rig.Updates.Count(u => u.Qr != null) == 2, "the refreshed QR");
            Assert.That(creds.AdvSecretKey, Is.Not.EqualTo(oldSecret));
            Assert.That(Convert.FromBase64String(creds.AdvSecretKey), Has.Length.EqualTo(32));
            var qr = rig.Updates.Where(u => u.Qr != null).Last().Qr!;
            Assert.That(qr, Does.StartWith("REF-1,"), "the ref on screen has not expired, no ref is spent");
            Assert.That(qr, Does.EndWith("," + creds.AdvSecretKey));

            // the ack works without creds.me: a notification ack carries no `from`
            var ack = rig.Server.WaitFor(n => n.tag == "ack" && n.attrs.GetValueOrDefault("id") == "r1", "the ack");
            Assert.That(ack.attrs, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["id"] = "r1", ["to"] = S_WHATSAPP_NET, ["class"] = "notification", ["type"] = "companion_reg_refresh",
            }));
        }

        [Test]
        public async Task CompanionRegRefresh_IsIgnored_WhenCredsMeIsSet_OrTheChildIsUnexpected()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var creds = rig.Socket.Creds!;
            var secret = creds.AdvSecretKey;

            rig.Server.Send(RegRefresh("something-else", "r2"));
            rig.Server.WaitFor(n => n.tag == "ack" && n.attrs.GetValueOrDefault("id") == "r2", "the ack");
            Assert.That(creds.AdvSecretKey, Is.EqualTo(secret));

            creds.Me = PairingCodeUtils.BuildPairingMe("27123456789");
            rig.Server.Send(RegRefresh("companion_reg_refresh", "r3"));
            rig.Server.WaitFor(n => n.tag == "ack" && n.attrs.GetValueOrDefault("id") == "r3", "the ack");
            Assert.That(creds.AdvSecretKey, Is.EqualTo(secret), "a paired session or pending pairing-code link keeps its secret");
        }

        [Test]
        public void AckWithoutMe_CarriesNoFromAttribute_ButMessageAcksDo()
        {
            var notification = StanzaAck.Build(Node("notification", new() { ["id"] = "n", ["from"] = S_WHATSAPP_NET, ["type"] = "companion_reg_refresh" }), null, null);
            Assert.That(notification.attrs.ContainsKey("from"), Is.False);
            var message = StanzaAck.Build(Node("message", new() { ["id"] = "m", ["from"] = "1@s.whatsapp.net" }), null, "me@s.whatsapp.net");
            Assert.That(message.attrs["from"], Is.EqualTo("me@s.whatsapp.net"));
        }

        // ------------------------------------------------------------------ 6. requestPairingCode

        private static bool IsCompanionHello(BinaryNode n) => n.tag == "iq" && n.content is BinaryNode[] c && c.Any(x => x.tag == "link_code_companion_reg");

        [Test]
        public async Task RequestPairingCode_Success_ReturnsTheCode_AndKeepsTheProvisionalCreds()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();

            var request = rig.Socket.RequestPairingCode("27123456789", "ABCD1234");
            var hello = rig.Server.WaitFor(IsCompanionHello, "companion_hello");
            Assert.That(request.IsCompleted, Is.False, "the code is only returned once the server answered");
            rig.Server.Send(Node("iq", new() { ["id"] = hello.attrs["id"], ["type"] = "result", ["from"] = S_WHATSAPP_NET }));

            Assert.That(await request.WaitAsync(Wait), Is.EqualTo("ABCD1234"));
            Assert.That(rig.Socket.Creds!.PairingCode, Is.EqualTo("ABCD1234"));
            Assert.That(rig.Socket.Creds.Me!.ID, Is.EqualTo("27123456789@s.whatsapp.net"));
        }

        [Test]
        public async Task RequestPairingCode_Refused_Throws_AndRestoresThePreviousCreds()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var creds = rig.Socket.Creds!;
            Assert.That(creds.Me, Is.Null);
            creds.PairingCode = "OLDCODE1";

            var request = rig.Socket.RequestPairingCode("27123456789", "ABCD1234");
            var hello = rig.Server.WaitFor(IsCompanionHello, "companion_hello");
            rig.Server.Send(Node("iq", new() { ["id"] = hello.attrs["id"], ["type"] = "error", ["from"] = S_WHATSAPP_NET },
                Node("error", new() { ["code"] = "400", ["text"] = "bad-request" })));

            var ex = Assert.ThrowsAsync<Boom>(async () => await request.WaitAsync(Wait));
            Assert.That(ex!.Message, Is.EqualTo("bad-request"));
            Assert.That(ex.Data.Data["code"], Is.EqualTo("400"));
            Assert.That(creds.Me, Is.Null, "the next connection must not log in with credentials that were never registered");
            Assert.That(creds.PairingCode, Is.EqualTo("OLDCODE1"));
        }

        // ------------------------------------------------------------------ 7. query waits

        [Test]
        public async Task Query_TimeoutThrowsBoom408_AndDuplicateInFlightTagThrowsBoom409()
        {
            using var rig = new Rig(fakeTime: true);
            await rig.ConnectAsync();

            var iq = () => Node("iq", new() { ["id"] = "same", ["type"] = "get", ["to"] = S_WHATSAPP_NET });
            var first = rig.Socket.QueryAsync(iq());
            rig.Server.WaitFor(n => n.attrs.GetValueOrDefault("id") == "same", "the first query");

            var duplicate = Assert.ThrowsAsync<Boom>(async () => await rig.Socket.QueryAsync(iq()));
            Assert.That(duplicate!.Data.StatusCode, Is.EqualTo(409));
            Assert.That(first.IsCompleted, Is.False, "the original waiter is undisturbed");

            rig.Time.Advance(TimeSpan.FromMilliseconds(rig.Socket.SocketConfig.DefaultQueryTimeoutMs + 1));
            var timeout = Assert.ThrowsAsync<Boom>(async () => await first.WaitAsync(Wait));
            Assert.That(timeout!.Data.StatusCode, Is.EqualTo(408));
        }

        // ------------------------------------------------------------------ 8. frame handler isolation

        [Test]
        public async Task ThrowingHandler_DoesNotStopTheOtherHandlers_NorTheConnection()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var ran = new ConcurrentQueue<string>();
            rig.Socket.Register("CB:m8-test,,child", _ => throw new InvalidOperationException("boom"));
            rig.Socket.Register("CB:m8-test", node => { ran.Enqueue(node.attrs["n"]); return Task.FromResult(true); });

            rig.Server.Send(Node("m8-test", new() { ["n"] = "1" }, Node("child")));
            rig.Server.Send(Node("m8-test", new() { ["n"] = "2" }, Node("child")));

            rig.WaitUntil(() => ran.Count == 2, "both frames reaching the second handler");
            Assert.That(ran.ToArray(), Is.EqualTo(new[] { "1", "2" }));
            Assert.That(rig.Socket.IsClosed, Is.False);
        }

        [Test]
        public async Task UndecodableFrame_EndsTheConnectionWithTheError()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();

            rig.Server.SendUndecryptableFrame();

            var close = rig.WaitForClose();
            Assert.That(close.LastDisconnect!.Error, Is.Not.Null);
            Assert.That(rig.Socket.IsClosed, Is.True);
        }

        // ------------------------------------------------------------------ 9. Noise certificate chain

        private sealed class Chain
        {
            public KeyPair Root = CryptoUtils.GenerateKeyPair();
            public KeyPair Intermediate = CryptoUtils.GenerateKeyPair();
            public KeyPair Static = CryptoUtils.GenerateKeyPair();

            public byte[] Build(KeyPair? intermediateSigner = null, KeyPair? leafSigner = null, uint intermediateIssuer = 0, uint leafIssuer = 1,
                uint intermediateSerial = 1, byte[]? leafKey = null, bool omitLeaf = false)
            {
                var iDetails = FakeWaServer.Details(intermediateSerial, intermediateIssuer, Intermediate.Public);
                var lDetails = FakeWaServer.Details(2, leafIssuer, leafKey ?? Static.Public);
                var chain = new CertChain
                {
                    Intermediate = new CertChain.Types.NoiseCertificate { Details = ByteString.CopyFrom(iDetails), Signature = ByteString.CopyFrom(FakeWaServer.Sign(intermediateSigner ?? Root, iDetails)) },
                };
                if (!omitLeaf)
                {
                    chain.Leaf = new CertChain.Types.NoiseCertificate { Details = ByteString.CopyFrom(lDetails), Signature = ByteString.CopyFrom(FakeWaServer.Sign(leafSigner ?? Intermediate, lDetails)) };
                }
                return chain.ToByteArray();
            }

            public NoiseCertificateRoot Config => new() { PublicKey = Root.Public, Serial = 0 };
        }

        private static void AssertRejected(Action verify, string messagePart)
        {
            var ex = Assert.Throws<Boom>(() => verify());
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(400));
            Assert.That(ex.Message, Does.Contain(messagePart));
        }

        [Test]
        public void Chain_ValidChainFromTheConfiguredRoot_IsAccepted()
        {
            var c = new Chain();
            Assert.DoesNotThrow(() => NoiseHandler.VerifyNoiseCertificateChain(c.Build(), c.Static.Public, c.Config));
        }

        [Test]
        public void Chain_ByDefaultOnlyTheWhatsAppRootIsTrusted()
        {
            var c = new Chain();
            AssertRejected(() => NoiseHandler.VerifyNoiseCertificateChain(c.Build(), c.Static.Public), "intermediate certificate signature invalid");
            Assert.That(Convert.ToHexString(BaileysCSharp.Core.WABinary.Constants.WA_CERT_DETAILS_PUBLIC_KEY).ToLowerInvariant(),
                Is.EqualTo("142375574d0a587166aae71ebe516437c4a28b73e3695c6ce1f7f9545da8ee6b"));
        }

        [Test]
        public void Chain_IntermediateSignedByAnotherKey_IsRejected()
        {
            var c = new Chain();
            AssertRejected(() => NoiseHandler.VerifyNoiseCertificateChain(c.Build(intermediateSigner: CryptoUtils.GenerateKeyPair()), c.Static.Public, c.Config),
                "intermediate certificate signature invalid");
        }

        [Test]
        public void Chain_LeafSignedByAnotherKey_IsRejected()
        {
            var c = new Chain();
            AssertRejected(() => NoiseHandler.VerifyNoiseCertificateChain(c.Build(leafSigner: CryptoUtils.GenerateKeyPair()), c.Static.Public, c.Config),
                "noise certificate signature invalid");
        }

        [Test]
        public void Chain_IntermediateIssuerSerialNotTheRootSerial_IsRejected()
        {
            var c = new Chain();
            AssertRejected(() => NoiseHandler.VerifyNoiseCertificateChain(c.Build(intermediateIssuer: 7), c.Static.Public, c.Config), "not issued by the root");
        }

        [Test]
        public void Chain_RootSerialFromTheConfigIsHonoured()
        {
            var c = new Chain();
            var config = new NoiseCertificateRoot { PublicKey = c.Root.Public, Serial = 7 };
            Assert.DoesNotThrow(() => NoiseHandler.VerifyNoiseCertificateChain(c.Build(intermediateIssuer: 7), c.Static.Public, config));
        }

        [Test]
        public void Chain_LeafIssuerSerialNotTheIntermediateSerial_IsRejected()
        {
            var c = new Chain();
            AssertRejected(() => NoiseHandler.VerifyNoiseCertificateChain(c.Build(leafIssuer: 9), c.Static.Public, c.Config), "not issued by the intermediate");
        }

        [Test]
        public void Chain_LeafKeyIsNotTheServerStaticKey_IsRejected()
        {
            var c = new Chain();
            var attackerStatic = CryptoUtils.GenerateKeyPair();
            // a perfectly valid chain replayed next to another static key
            AssertRejected(() => NoiseHandler.VerifyNoiseCertificateChain(c.Build(), attackerStatic.Public, c.Config), "does not match the server static key");
        }

        [Test]
        public void Chain_MissingParts_AreRejected()
        {
            var c = new Chain();
            AssertRejected(() => NoiseHandler.VerifyNoiseCertificateChain(c.Build(omitLeaf: true), c.Static.Public, c.Config), "invalid noise leaf certificate");
            AssertRejected(() => NoiseHandler.VerifyNoiseCertificateChain([0xff, 0xff, 0xff], c.Static.Public, c.Config), "invalid noise certificate chain");

            var noSerial = new CertChain.Types.NoiseCertificate.Types.Details { IssuerSerial = 0, Key = ByteString.CopyFrom(c.Intermediate.Public) }.ToByteArray();
            var chain = new CertChain
            {
                Intermediate = new CertChain.Types.NoiseCertificate { Details = ByteString.CopyFrom(noSerial), Signature = ByteString.CopyFrom(FakeWaServer.Sign(c.Root, noSerial)) },
            }.ToByteArray();
            AssertRejected(() => NoiseHandler.VerifyNoiseCertificateChain(chain, c.Static.Public, c.Config), "missing its serial");
        }

        [Test]
        public async Task Handshake_WithAValidChain_Connects()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            Assert.That(rig.Socket.IsConnected, Is.True);
        }

        [Test]
        public async Task Handshake_WithAChainFromAnotherRoot_FailsWith400()
        {
            using var rig = new Rig(wrongRoot: true);
            var connect = rig.Socket.ConnectAsync();
            // the client never finishes the handshake, so the server side gives up
            var handshake = Task.Run(() => rig.Server.HandshakeAsync(null, TimeSpan.FromSeconds(3))).ContinueWith(_ => { });

            var ex = Assert.ThrowsAsync<Boom>(async () => await connect.WaitAsync(Wait));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(400));
            Assert.That(ex.Message, Does.Contain("intermediate certificate signature invalid"));
            Assert.That(rig.Socket.IsClosed, Is.True);
            _ = handshake;
        }
    }
}
