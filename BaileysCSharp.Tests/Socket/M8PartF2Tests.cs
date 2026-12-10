using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Interfaces;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Signal;
using Microsoft.Extensions.Time.Testing;
using Proto;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M8 part F2: channel (newsletter) media upload (unencrypted, <c>/newsletter/newsletter-*</c> paths, upload handle), the channel stanza (plaintext,
    /// media_id, meta), edit and delete, and ack tracking with the real socket over the fake transport and server.
    /// </summary>
    public class M8PartF2Tests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        private const string MePn = "27000000001:3@s.whatsapp.net";
        private const string MeLid = "9000000001:3@lid";
        private const string Channel = "120363285541953068@newsletter";

        // ------------------------------------------------------------------ rig

        private sealed class UploadCall
        {
            public MediaUploadOptions Options = null!;
            public byte[] Body = [];
        }

        private sealed class TestSocket : WASocket
        {
            public List<UploadCall> Uploads { get; } = new();
            public string? Handle { get; set; } = "HANDLE-1";
            public string DirectPath { get; set; } = "/v/t/newsletter/x";

            public TestSocket(SocketConfig config) : base(config) { }

            protected override async Task<MediaUploadResult> WaUploadToServer(Stream stream, MediaUploadOptions options)
            {
                using var copy = new MemoryStream();
                stream.Position = 0;
                await stream.CopyToAsync(copy);
                Uploads.Add(new UploadCall { Options = options, Body = copy.ToArray() });
                return new MediaUploadResult { Url = "https://mmg.whatsapp.net" + DirectPath, DirectPath = DirectPath, Handle = Handle };
            }

            public bool HasServerId(string id) => NewsletterServerIds.Get(PendingMessageAcks.Key(Channel, id)) != null;
            public int PendingCount => PendingAcks.Count;
        }

        private sealed class Rig : IDisposable
        {
            public CapturingLogger Errors { get; } = new() { Level = LogLevel.Fatal };
            public FakeTransport Transport { get; } = new();
            public FakeWaServer Server { get; }
            public FakeTimeProvider Time { get; } = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
            public TestSocket Socket { get; }
            private readonly SocketConfig config;

            public Rig(Func<Message, string[], Message>? patch = null, LiteDbStore? store = null)
            {
                Server = new FakeWaServer(Transport);
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                creds.Account = new BaileysCSharp.Core.Auth.Account { Details = [1], AccountSignature = [2], AccountSignatureKey = [3], DeviceSignature = [4] };
                config = new SocketConfig
                {
                    SessionName = "m8f2-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = new InMemorySignalKeyStore() },
                    Logger = Errors,
                    TransportFactory = () => Transport,
                    NoiseCertificateRoot = Server.Root,
                    TimeProvider = Time,
                    DefaultQueryTimeoutMs = 5000,
                };
                if (patch != null) config.PatchMessageBeforeSending = patch;
                if (store != null)
                {
                    config.GetMessage = (key, ct) => store.GetMessageAsync(key, ct);
                    config.StateReader = store;
                }
                Socket = new TestSocket(config);
                store?.Bind(Socket.EV);
            }

            public async Task ConnectAsync()
            {
                var connect = Socket.ConnectAsync();
                var handshake = Server.HandshakeAsync();
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
            }

            public BinaryNode Stanza(string id) => Server.WaitFor(n => n.tag == "message" && n.getattr("id") == id, "the stanza of " + id);

            public void Ack(string id, string? serverId = null, string? edit = null, string? error = null)
            {
                var ack = new BinaryNode("ack") { attrs = new() { ["class"] = "message", ["from"] = Channel, ["id"] = id } };
                if (serverId != null) ack.attrs["server_id"] = serverId;
                if (edit != null) ack.attrs["edit"] = edit;
                if (error != null) ack.attrs["error"] = error;
                Server.Send(ack);
            }

            public void Dispose()
            {
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static BinaryNode[] Children(BinaryNode node) => node.content as BinaryNode[] ?? [];
        private static BinaryNode Child(BinaryNode node, string tag) => Children(node).Single(c => c.tag == tag);
        private static Message Plaintext(BinaryNode stanza) => Message.Parser.ParseFrom((byte[])Child(stanza, "plaintext").content);

        // ------------------------------------------------------------------ 1. upload path and handle

        [TestCase("image", true, "/newsletter/newsletter-image")]
        [TestCase("video", true, "/newsletter/newsletter-video")]
        [TestCase("audio", true, "/newsletter/newsletter-audio")]
        [TestCase("ptt", true, "/newsletter/newsletter-ptt")]
        [TestCase("ptv", true, "/newsletter/newsletter-ptv")]
        [TestCase("gif", true, "/newsletter/newsletter-gif")]
        [TestCase("sticker", true, "/newsletter/newsletter-sticker")]
        [TestCase("Image", true, "/newsletter/newsletter-image")]
        [TestCase("document", true, "/mms/document")]
        [TestCase("Image", false, "/mms/image")]
        [TestCase("Sticker", false, "/mms/image")]
        [TestCase("Video", false, "/mms/video")]
        [TestCase("sticker", false, "/mms/image")]
        public void ResolveUploadPath_PicksTheNewsletterPathOnlyForNewsletterUploads(string mediaType, bool newsletter, string expected)
            => Assert.That(MediaMessageUtil.ResolveUploadPath(mediaType, newsletter), Is.EqualTo(expected));

        private sealed class Handler : HttpMessageHandler
        {
            public List<HttpRequestMessage> Requests { get; } = new();
            public string Body { get; set; } = "{\"url\":\"https://mmg/x\",\"direct_path\":\"/d\",\"handle\":\"H-77\"}";
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body) });
            }
        }

        [Test]
        public async Task Upload_ToTheNewsletterPath_ReturnsTheHandle()
        {
            var handler = new Handler();
            var conn = new MediaConnInfo { Auth = "auth", Hosts = [new MediaHost { HostName = "h.example" }] };
            var result = await MediaMessageUtil.GetWAUploadToServer(new SocketConfig(), new MemoryStream([1, 2, 3]),
                new MediaUploadOptions { MediaType = "ptv", FileEncSha256B64 = "a+b/c==", Newsletter = true }, _ => Task.FromResult(conn), new HttpClient(handler));

            Assert.That(handler.Requests.Single().RequestUri!.AbsoluteUri, Is.EqualTo("https://h.example/newsletter/newsletter-ptv/a-b_c?auth=auth&token=a-b_c"));
            Assert.That(result.Handle, Is.EqualTo("H-77"));
            Assert.That(result.DirectPath, Is.EqualTo("/d"));
        }

        [Test]
        public async Task Upload_WithoutTheNewsletterOption_UsesTheRegularPath()
        {
            var handler = new Handler();
            var conn = new MediaConnInfo { Auth = "auth", Hosts = [new MediaHost { HostName = "h.example" }] };
            await MediaMessageUtil.GetWAUploadToServer(new SocketConfig(), new MemoryStream([1]),
                new MediaUploadOptions { MediaType = "Image", FileEncSha256B64 = "x" }, _ => Task.FromResult(conn), new HttpClient(handler));
            Assert.That(handler.Requests.Single().RequestUri!.AbsolutePath, Is.EqualTo("/mms/image/x"));
        }

        [Test]
        public void IsSameUpload_NeedsBothPathsToMatch()
        {
            var image = new Message.Types.ImageMessage { Url = "https://u", DirectPath = "/p" };
            NewsletterMediaHandles.Register(image, "H");
            var entry = NewsletterMediaHandles.Get(image)!;
            Assert.That(entry.Handle, Is.EqualTo("H"));
            Assert.That(NewsletterMediaHandles.IsSameUpload(entry, image), Is.True);

            Assert.That(NewsletterMediaHandles.IsSameUpload(entry, new Message.Types.ImageMessage { Url = "https://u", DirectPath = "/other" }), Is.False, "a changed path drops the handle");
            Assert.That(NewsletterMediaHandles.IsSameUpload(entry, new Message.Types.ImageMessage { Url = "https://u" }), Is.False);
            Assert.That(NewsletterMediaHandles.Get(new Message.Types.ImageMessage { Url = "https://u", DirectPath = "/p" }), Is.Null, "the handle belongs to the payload object");

            var none = new Message.Types.ImageMessage();
            NewsletterMediaHandles.Register(none, "H2");
            Assert.That(NewsletterMediaHandles.IsSameUpload(NewsletterMediaHandles.Get(none)!, none), Is.False, "an upload without paths is never the same");
        }

        // ------------------------------------------------------------------ 2. stanza shapes

        [Test]
        public async Task Text_Stanza_IsPlaintextWithoutMeta_AndDoesNotWaitForTheAck()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "hello channel" });

            var stanza = rig.Stanza(sent!.Key.Id);
            Assert.That(stanza.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["to"] = Channel, ["id"] = sent.Key.Id, ["type"] = "text" }));
            var children = Children(stanza);
            Assert.That(children.Select(c => c.tag), Is.EqualTo(new[] { "plaintext" }));
            Assert.That(children[0].attrs, Is.Empty);
            Assert.That(Plaintext(stanza).ExtendedTextMessage.Text, Is.EqualTo("hello channel"));
            Assert.That(sent.Key.ServerId, Is.Null, "the ack of a post is not awaited (as upstream)");
            Assert.That(rig.Socket.PendingCount, Is.EqualTo(1), "the ack is registered and waits for the receive side");
        }

        [Test]
        public async Task Post_AckLearnedLater_StoresTheServerId_AndEndsThePendingEntry()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "x" });
            rig.Stanza(sent!.Key.Id);

            rig.Ack(sent.Key.Id, "555");
            Assert.That(SpinWait.SpinUntil(() => rig.Socket.HasServerId(sent.Key.Id), Wait), Is.True);
            Assert.That(rig.Socket.PendingCount, Is.EqualTo(0));
        }

        [Test]
        public async Task SubscriberOnly_AddsMetaIsWamoSub()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "x" }, new NewsletterSendOptions { SubscriberOnly = true });

            var meta = Child(rig.Stanza(sent!.Key.Id), "meta");
            Assert.That(meta.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["is_wamo_sub"] = "true" }));
        }

        public static IEnumerable<TestCaseData> MediaCases()
        {
            yield return new TestCaseData(NewsletterMediaKind.Image, "image", "image", "ImageMessage").SetName("Media_Image");
            yield return new TestCaseData(NewsletterMediaKind.Video, "video", "video", "VideoMessage").SetName("Media_Video");
            yield return new TestCaseData(NewsletterMediaKind.Ptv, "ptv", "ptv", "PtvMessage").SetName("Media_Ptv");
            yield return new TestCaseData(NewsletterMediaKind.Gif, "gif", "gif", "VideoMessage").SetName("Media_Gif");
            yield return new TestCaseData(NewsletterMediaKind.Audio, "audio", "audio", "AudioMessage").SetName("Media_Audio");
            yield return new TestCaseData(NewsletterMediaKind.Ptt, "ptt", "ptt", "AudioMessage").SetName("Media_Ptt");
            yield return new TestCaseData(NewsletterMediaKind.Sticker, "sticker", "sticker", "StickerMessage").SetName("Media_Sticker");
            yield return new TestCaseData(NewsletterMediaKind.Document, "document", "document", "DocumentMessage").SetName("Media_Document");
        }

        [TestCaseSource(nameof(MediaCases))]
        public async Task Media_IsUploadedUnencryptedToItsPath_AndThePostCarriesTheHandle(NewsletterMediaKind kind, string uploadType, string mediaType, string property)
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var bytes = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterMediaMessage { Kind = kind, Media = new MemoryStream(bytes), Caption = kind is NewsletterMediaKind.Image or NewsletterMediaKind.Video ? "cap" : null });

            var upload = rig.Socket.Uploads.Single();
            Assert.That(upload.Options.Newsletter, Is.True);
            Assert.That(upload.Options.MediaType, Is.EqualTo(uploadType));
            Assert.That(upload.Body, Is.EqualTo(bytes), "no media encryption");
            Assert.That(upload.Options.FileEncSha256B64, Is.EqualTo(Convert.ToBase64String(SHA256.HashData(bytes))));

            var stanza = rig.Stanza(sent!.Key.Id);
            Assert.That(stanza.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["to"] = Channel, ["id"] = sent.Key.Id, ["type"] = "media", ["media_id"] = "HANDLE-1" }));
            var plaintext = Child(stanza, "plaintext");
            Assert.That(plaintext.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["mediatype"] = mediaType }));
            Assert.That(Children(stanza).Any(c => c.tag == "meta"), Is.False);

            var message = Plaintext(stanza);
            var payload = typeof(Message).GetProperty(property)!.GetValue(message)!;
            string Get(string name) => payload.GetType().GetProperty(name)!.GetValue(payload)!.ToString()!;
            Assert.That(Get("DirectPath"), Is.EqualTo("/v/t/newsletter/x"));
            Assert.That(Get("Url"), Does.EndWith("/v/t/newsletter/x"));
            Assert.That(Get("FileLength"), Is.EqualTo("5000"));
            Assert.That(((Google.Protobuf.ByteString)payload.GetType().GetProperty("FileSha256")!.GetValue(payload)!).ToByteArray(), Is.EqualTo(SHA256.HashData(bytes)));
            Assert.That(((Google.Protobuf.ByteString)payload.GetType().GetProperty("MediaKey")!.GetValue(payload)!).Length, Is.EqualTo(0), "no media key");
            if (kind == NewsletterMediaKind.Ptv) Assert.That(message.VideoMessage, Is.Null, "a video note is a ptvMessage");
            if (kind == NewsletterMediaKind.Gif) Assert.That(message.VideoMessage.GifPlayback, Is.True);
            if (kind == NewsletterMediaKind.Ptt) Assert.That(message.AudioMessage.Ptt, Is.True);
            if (kind == NewsletterMediaKind.Sticker) Assert.That(message.StickerMessage.StickerSentTs, Is.GreaterThan(0));
        }

        [Test]
        public async Task Media_WithoutAHandle_HasNoMediaId()
        {
            using var rig = new Rig();
            rig.Socket.Handle = null;
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterMediaMessage { Kind = NewsletterMediaKind.Image, Media = new MemoryStream([1, 2, 3]) });
            Assert.That(rig.Stanza(sent!.Key.Id).attrs.ContainsKey("media_id"), Is.False);
        }

        [Test]
        public async Task Media_WhenAHookReplacesTheUpload_DropsTheHandle()
        {
            // the hook clones the payload with another upload: the handle no longer belongs to it
            using var rig = new Rig(patch: (m, _) =>
            {
                var copy = m.Clone();
                copy.ImageMessage.DirectPath = "/changed";
                return copy;
            });
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterMediaMessage { Kind = NewsletterMediaKind.Image, Media = new MemoryStream([1, 2, 3]) });
            var stanza = rig.Stanza(sent!.Key.Id);
            Assert.That(stanza.attrs.ContainsKey("media_id"), Is.False);
            Assert.That(Plaintext(stanza).ImageMessage.DirectPath, Is.EqualTo("/changed"));
        }

        [Test]
        public async Task Media_WhenAHookClonesWithoutChangingTheUpload_KeepsTheHandle()
        {
            using var rig = new Rig(patch: (m, _) => m.Clone());
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterMediaMessage { Kind = NewsletterMediaKind.Image, Media = new MemoryStream([1, 2, 3]) });
            Assert.That(rig.Stanza(sent!.Key.Id).getattr("media_id"), Is.EqualTo("HANDLE-1"));
        }

        [Test]
        public async Task Media_FromAStreamThatCannotSeek_IsStagedAndUploaded()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var bytes = new byte[] { 9, 8, 7, 6, 5 };
            await rig.Socket.SendNewsletterMessage(Channel, new NewsletterMediaMessage { Kind = NewsletterMediaKind.Audio, Media = new ForwardOnly(bytes) });
            Assert.That(rig.Socket.Uploads.Single().Body, Is.EqualTo(bytes));
        }

        private sealed class ForwardOnly : Stream
        {
            private readonly MemoryStream inner;
            public ForwardOnly(byte[] data) => inner = new MemoryStream(data);
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [Test]
        public async Task Poll_SingleSelect_IsV3_WithPollMeta()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterPollMessage { Name = "Best?", Values = ["a", "b"], SelectableCount = 1 });

            var stanza = rig.Stanza(sent!.Key.Id);
            Assert.That(stanza.getattr("type"), Is.EqualTo("poll"));
            Assert.That(Child(stanza, "meta").attrs, Is.EquivalentTo(new Dictionary<string, string> { ["polltype"] = "creation", ["contenttype"] = "text" }));
            Assert.That(Child(stanza, "plaintext").attrs, Is.Empty);
            var message = Plaintext(stanza);
            Assert.That(message.PollCreationMessageV3.Name, Is.EqualTo("Best?"));
            Assert.That(message.PollCreationMessageV3.Options.Select(o => o.OptionName), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(message.MessageContextInfo.MessageSecret.Length, Is.EqualTo(32));
        }

        [Test]
        public async Task Poll_MultipleChoice_UsesThePlainPollMessage_AndSubscriberOnlyMerges()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterPollMessage { Name = "q", Values = ["a", "b", "c"], SelectableCount = 2 }, new NewsletterSendOptions { SubscriberOnly = true });

            var stanza = rig.Stanza(sent!.Key.Id);
            Assert.That(Children(stanza).Count(c => c.tag == "meta"), Is.EqualTo(1), "every meta attribute goes into one node");
            Assert.That(Child(stanza, "meta").attrs, Is.EquivalentTo(new Dictionary<string, string> { ["polltype"] = "creation", ["contenttype"] = "text", ["is_wamo_sub"] = "true" }));
            Assert.That(Plaintext(stanza).PollCreationMessage.SelectableOptionsCount, Is.EqualTo(2u));
        }

        [Test]
        public async Task Poll_ImageContentType_SaysImage()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterPollMessage { Name = "q", Values = ["a", "b"], SelectableCount = 2, ContentType = NewsletterPollContentType.Image, OptionImageHashes = [new byte[32], new byte[32]] });
            var stanza = rig.Stanza(sent!.Key.Id);
            Assert.That(Child(stanza, "meta").getattr("contenttype"), Is.EqualTo("image"));
            Assert.That(Plaintext(stanza).PollCreationMessageV3, Is.Not.Null, "image polls are v3");
        }

        // ------------------------------------------------------------------ 3. edit and revoke

        [Test]
        public async Task Edit_SendsEdit3_ForTheOriginalId_WithTheEditedPayload_AndWaitsForTheAck()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var key = new MessageKey { RemoteJid = Channel, FromMe = true, Id = "POST1" };
            var task = rig.Socket.SendNewsletterMessage(Channel, new NewsletterEditMessage { Key = key, Text = "edited" });

            var stanza = rig.Stanza("POST1");
            Assert.That(stanza.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["to"] = Channel, ["id"] = "POST1", ["type"] = "text", ["edit"] = "3" }));
            Assert.That(Plaintext(stanza).ExtendedTextMessage.Text, Is.EqualTo("edited"), "the edited payload itself, not a protocol message");
            Assert.That(Child(stanza, "plaintext").attrs, Is.Empty);
            Assert.That(task.IsCompleted, Is.False, "an edit waits for its ack");

            rig.Ack("POST1", "900", edit: "3");
            var result = await task.WaitAsync(Wait);
            Assert.That(result!.Message.ProtocolMessage.Type, Is.EqualTo(Message.Types.ProtocolMessage.Types.Type.MessageEdit));
            Assert.That(result.Message.ProtocolMessage.EditedMessage.ExtendedTextMessage.Text, Is.EqualTo("edited"));
            Assert.That(result.Message.ProtocolMessage.Key.Id, Is.EqualTo("POST1"));
            Assert.That(result.Key.Id, Is.Not.EqualTo("POST1"), "the edit is its own message");
            Assert.That(rig.Socket.PendingCount, Is.EqualTo(0));
        }

        [Test]
        public async Task Revoke_SendsEdit8_WithoutPayload()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var key = new MessageKey { RemoteJid = Channel, FromMe = true, Id = "POST2", ServerId = "321" };
            var task = rig.Socket.SendNewsletterMessage(Channel, new NewsletterRevokeMessage { Key = key });

            var stanza = rig.Stanza("POST2");
            Assert.That(stanza.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["to"] = Channel, ["id"] = "POST2", ["type"] = "text", ["edit"] = "8" }));
            var plaintext = Child(stanza, "plaintext");
            Assert.That(plaintext.attrs, Is.Empty);
            Assert.That(plaintext.content, Is.Null, "a delete has no payload");
            Assert.That(Children(stanza).Count, Is.EqualTo(1));

            rig.Ack("POST2", edit: "8");
            var result = await task.WaitAsync(Wait);
            Assert.That(result!.Message.ProtocolMessage.Type, Is.EqualTo(Message.Types.ProtocolMessage.Types.Type.Revoke));
        }

        [Test]
        public async Task Revoke_WithoutAServerId_IsRefused_UnlessTheAckOfThePostWasSeen()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var key = new MessageKey { RemoteJid = Channel, FromMe = true, Id = "POST3" };
            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendNewsletterMessage(Channel, new NewsletterRevokeMessage { Key = key }));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(400));
            Assert.That(ex.Message, Does.Contain("server ID"));

            var sent = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "x" }, new NewsletterSendOptions { MessageId = "POST3" });
            rig.Stanza("POST3");
            rig.Ack("POST3", "42");
            Assert.That(SpinWait.SpinUntil(() => rig.Socket.HasServerId("POST3"), Wait), Is.True);

            var task = rig.Socket.SendNewsletterMessage(Channel, new NewsletterRevokeMessage { Key = key });
            Assert.That(SpinWait.SpinUntil(() => rig.Server.Count(n => n.tag == "message" && n.getattr("edit") == "8") == 1, Wait), Is.True);
            rig.Ack("POST3", edit: "8");
            await task.WaitAsync(Wait);
            Assert.That(sent, Is.Not.Null);
        }

        // ------------------------------------------------------------------ receipts for channel messages, with the store bound like the console app

        private sealed class CapturingLogger : ILogger
        {
            public System.Collections.Concurrent.ConcurrentQueue<string> Errors { get; } = new();
            public void Error(Exception ex, string message) => Errors.Enqueue(message + ": " + ex);
            public void Error(object? obj, string message) => Errors.Enqueue(message);
            public void Error(string message) => Errors.Enqueue(message);
            public void Warn(object? obj, string message) { }
            public void Warn(string message) { }
            public void Info(string message) { }
            public void Info(object? obj, string message) { }
            public void Debug(string message) { }
            public void Debug(object? obj, string message) { }
            public void Trace(string message) { }
            public void Trace(object? obj, string message) { }
            public void Raw(object obj, string message) { }
            public LogLevel Level { get; set; }
        }

        private static BinaryNode ChannelReceipt(string id, string? type, string? participant, string[]? listIds, string? serverId, string? t = "1800000100", string from = Channel)
        {
            var node = new BinaryNode("receipt") { attrs = new() { ["from"] = from, ["id"] = id } };
            if (type != null) node.attrs["type"] = type;
            if (participant != null) node.attrs["participant"] = participant;
            if (serverId != null) node.attrs["server_id"] = serverId;
            if (t != null) node.attrs["t"] = t;
            if (listIds != null)
                node.content = new[] { new BinaryNode("list") { content = listIds.Select(i => new BinaryNode("item") { attrs = new() { ["id"] = i } }).ToArray() } };
            return node;
        }

        [Test]
        public async Task ChannelReceipts_WithTheStoreBound_NeverRaiseAnUnexpectedError()
        {
            var folder = Path.Combine(Path.GetTempPath(), "m8f2-store-" + Guid.NewGuid().ToString("N"));
            using var store = new LiteDbStore(folder, Quiet);
            try
            {
                using var rig = new Rig(null, store);
                await rig.ConnectAsync();

                var post = await rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "post" }, new NewsletterSendOptions { MessageId = "POSTR1" });
                rig.Stanza("POSTR1");
                rig.Ack("POSTR1", "102");
                Assert.That(SpinWait.SpinUntil(() => rig.Socket.HasServerId("POSTR1"), Wait), Is.True);

                var revoke = rig.Socket.SendNewsletterMessage(Channel, new NewsletterRevokeMessage { Key = new MessageKey { RemoteJid = Channel, FromMe = true, Id = "POSTR1", ServerId = "102" } });
                SpinWait.SpinUntil(() => rig.Server.Count(n => n.tag == "message" && n.getattr("edit") == "8") == 1, Wait);
                rig.Ack("POSTR1", edit: "8");
                await revoke.WaitAsync(Wait);

                var n = 0;
                foreach (var id in new[] { "POSTR1", "NOT-IN-STORE" })
                foreach (var type in new string?[] { null, "read", "played", "sender", "server-error", "inactive" })
                foreach (var participant in new string?[] { null, "27111@s.whatsapp.net" })
                foreach (var list in new string[]?[] { null, new[] { "POSTR1", "OTHER" } })
                foreach (var serverId in new string?[] { null, "102" })
                {
                    n++;
                    rig.Server.Send(ChannelReceipt(id, type, participant, list, serverId));
                }
                // a receipt from our own account (another device of ours) without a recipient: there is no chat to attribute it to
                foreach (var type in new string?[] { null, "read", "read-self", "played", "sender", "server-error" })
                    rig.Server.Send(ChannelReceipt("POSTR1", type, null, null, null, from: MePn));
                // a marker request proves the receipts were handled in order
                rig.Server.Send(ChannelReceipt("LAST", "read", null, null, null));
                var acked = SpinWait.SpinUntil(() => rig.Server.Count(x => x.tag == "ack" && x.getattr("id") == "LAST") >= 1 || !rig.Errors.Errors.IsEmpty, Wait);
                Assert.That(rig.Errors.Errors, Is.Empty, string.Join("\n", rig.Errors.Errors));
                Assert.That(acked, Is.True, "the marker receipt was acked; sent: " + string.Join(",", rig.Server.Received.Select(x => x.tag + ":" + x.getattr("id")).TakeLast(8)));
                Assert.That(n, Is.GreaterThan(50));
            }
            finally
            {
                try { Directory.Delete(folder, true); } catch { /* best effort */ }
            }
        }

        [Test]
        public void Mutations_AreValidated()
        {
            using var rig = new Rig();
            var wrongChannel = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendNewsletterMessage(Channel, new NewsletterEditMessage { Key = new MessageKey { RemoteJid = "999@newsletter", Id = "A" }, Text = "x" }));
            Assert.That(wrongChannel!.Data.StatusCode, Is.EqualTo(400));
            var noId = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendNewsletterMessage(Channel, new NewsletterEditMessage { Key = new MessageKey { RemoteJid = Channel }, Text = "x" }));
            Assert.That(noId!.Message, Does.Contain("original message ID"));
            Assert.ThrowsAsync<Exception>(() => rig.Socket.SendNewsletterMessage("123@g.us", new NewsletterTextMessage { Text = "x" }));
        }

        // ------------------------------------------------------------------ 4. ack tracking

        [Test]
        public async Task AwaitServerAck_Post_ReturnsTheServerIdOnTheKey()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var task = rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "x" }, new NewsletterSendOptions { AwaitServerAck = true, MessageId = "AW1" });
            rig.Stanza("AW1");
            Assert.That(task.IsCompleted, Is.False);

            rig.Ack("AW1", "1234");
            var sent = await task.WaitAsync(Wait);
            Assert.That(sent!.Key.ServerId, Is.EqualTo("1234"));
            Assert.That(sent.Status, Is.EqualTo(WebMessageInfo.Types.Status.ServerAck));
            Assert.That(SpinWait.SpinUntil(() => rig.Socket.HasServerId("AW1"), Wait), Is.True, "the receive side still stores the id (a post's ack is no mutation ack)");
        }

        [Test]
        public async Task AwaitServerAck_ErrorAck_ThrowsServerRejected()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var task = rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "x" }, new NewsletterSendOptions { AwaitServerAck = true, MessageId = "ER1" });
            rig.Stanza("ER1");
            rig.Ack("ER1", error: "421");

            var ex = Assert.ThrowsAsync<Boom>(async () => await task.WaitAsync(Wait));
            Assert.That(ex!.Message, Is.EqualTo("Server rejected the message"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(421));
            Assert.That(rig.Socket.PendingCount, Is.EqualTo(0));
        }

        [Test]
        public async Task Edit_ErrorAck_ThrowsServerRejected()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var task = rig.Socket.SendNewsletterMessage(Channel, new NewsletterEditMessage { Key = new MessageKey { RemoteJid = Channel, Id = "ER2" }, Text = "x" });
            rig.Stanza("ER2");
            rig.Ack("ER2", edit: "3", error: "500");

            var ex = Assert.ThrowsAsync<Boom>(async () => await task.WaitAsync(Wait));
            Assert.That(ex!.Message, Is.EqualTo("Server rejected the message"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(500));
        }

        [Test]
        public async Task Edit_WithoutAnAck_TimesOutWithBoom408()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var task = rig.Socket.SendNewsletterMessage(Channel, new NewsletterEditMessage { Key = new MessageKey { RemoteJid = Channel, Id = "TO1" }, Text = "x" });
            rig.Stanza("TO1");
            Assert.That(task.IsCompleted, Is.False);

            rig.Time.Advance(TimeSpan.FromMilliseconds(5001));
            var ex = Assert.ThrowsAsync<Boom>(async () => await task.WaitAsync(Wait));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo((int)DisconnectReason.TimedOut));
            Assert.That(ex.Message, Does.Contain("Timed out"));
        }

        [Test]
        public async Task AwaitServerAck_WithoutAnAck_TimesOutWithBoom408_AndForgetsTheEntry()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var task = rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "x" }, new NewsletterSendOptions { AwaitServerAck = true, MessageId = "TO2" });
            rig.Stanza("TO2");

            rig.Time.Advance(TimeSpan.FromMilliseconds(5001));
            var ex = Assert.ThrowsAsync<Boom>(async () => await task.WaitAsync(Wait));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(408));
            Assert.That(rig.Socket.PendingCount, Is.EqualTo(0));
        }

        [Test]
        public async Task PostWithoutAnAck_EndsItsPendingEntryAfterTheRetention()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            await rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "x" }, new NewsletterSendOptions { MessageId = "RET1" });
            rig.Stanza("RET1");
            Assert.That(rig.Socket.PendingCount, Is.EqualTo(1));

            rig.Time.Advance(TimeSpan.FromMilliseconds(10_001));
            Assert.That(SpinWait.SpinUntil(() => rig.Socket.PendingCount == 0, Wait), Is.True, "2 x the query timeout");
        }

        [Test]
        public async Task SameIdTwice_WhileTheFirstAwaitsItsAck_IsRefusedWith409()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            await rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "x" }, new NewsletterSendOptions { MessageId = "DUP" });
            rig.Stanza("DUP");

            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "y" }, new NewsletterSendOptions { MessageId = "DUP" }));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(409));
        }

        [Test]
        public async Task Edit_FollowsTheAckOfThePostItTargets()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            await rig.Socket.SendNewsletterMessage(Channel, new NewsletterTextMessage { Text = "x" }, new NewsletterSendOptions { MessageId = "ORD" });
            rig.Stanza("ORD");

            var edit = rig.Socket.SendNewsletterMessage(Channel, new NewsletterEditMessage { Key = new MessageKey { RemoteJid = Channel, Id = "ORD" }, Text = "y" });
            await Task.Delay(200);
            Assert.That(rig.Server.Count(n => n.tag == "message" && n.getattr("edit") == "3"), Is.EqualTo(0), "the edit waits for the ack of the post");

            rig.Ack("ORD", "7");
            rig.Server.WaitFor(n => n.tag == "message" && n.getattr("edit") == "3", "the edit stanza");
            rig.Ack("ORD", "7", edit: "3");
            await edit.WaitAsync(Wait);
        }

        [Test]
        public async Task ClosedConnection_FailsAnAwaitedAckWithTheConnectionError()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var task = rig.Socket.SendNewsletterMessage(Channel, new NewsletterEditMessage { Key = new MessageKey { RemoteJid = Channel, Id = "CL1" }, Text = "x" });
            rig.Stanza("CL1");

            rig.Transport.PushClose();
            var ex = Assert.ThrowsAsync<Boom>(async () => await task.WaitAsync(Wait));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo((int)DisconnectReason.ConnectionClosed));
        }

        // ------------------------------------------------------------------ 5. stanza builder (pure)

        [Test]
        public void BuildStanza_AdditionalAttributesGoLast_AndPollResultGetsASnapshotMeta()
        {
            var message = new Message { PollResultSnapshotMessage = new Message.Types.PollResultSnapshotMessage { Name = "n" } };
            var stanza = NewsletterMessageUtil.BuildStanza(Channel, "ID", message, NewsletterMutation.None, true, null, null, new Dictionary<string, string> { ["x"] = "1" });
            Assert.That(stanza.attrs.Keys, Is.EqualTo(new[] { "to", "id", "type", "x" }));
            Assert.That(stanza.getattr("type"), Is.EqualTo("poll"));
            Assert.That(Child(stanza, "meta").attrs, Is.EquivalentTo(new Dictionary<string, string> { ["polltype"] = "result_snapshot", ["is_wamo_sub"] = "true" }));
        }

        [Test]
        public void BuildStanza_UrlEdit_IsMedia_ButHasNoMediaId()
        {
            var stanza = NewsletterMessageUtil.BuildStanza(Channel, "ID", new Message { ExtendedTextMessage = new Message.Types.ExtendedTextMessage { Text = "x" } }, NewsletterMutation.Edit, false, "url", "H", null);
            Assert.That(stanza.getattr("type"), Is.EqualTo("media"));
            Assert.That(Child(stanza, "plaintext").getattr("mediatype"), Is.EqualTo("url"));
            Assert.That(stanza.attrs.ContainsKey("media_id"), Is.False);
            Assert.That(stanza.getattr("edit"), Is.EqualTo("3"));
        }

        [Test]
        public void BuildStanza_MutationsAreNotMarkedSubscriberOnlyAndHaveNoPollMeta()
        {
            var poll = NewsletterMessageUtil.BuildPoll(new NewsletterPollMessage { Name = "q", Values = ["a", "b"] });
            var stanza = NewsletterMessageUtil.BuildStanza(Channel, "ID", poll, NewsletterMutation.Edit, false, null, null, null);
            Assert.That(Children(stanza).Any(c => c.tag == "meta"), Is.False);
            Assert.That(stanza.getattr("type"), Is.EqualTo("text"), "a mutation is always type text");
        }

        [Test]
        public void SendMessage_StillRejectsNewsletterJids()
        {
            using var rig = new Rig();
            Assert.ThrowsAsync<Exception>(() => rig.Socket.SendMessage(Channel, new BaileysCSharp.Core.Types.Sending.NonMedia.TextMessageContent { Text = "x" }));
        }
    }
}
