using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Media;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Signal;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Proto;
using SkiaSharp;
using System.Text.Json.Nodes;
using AssociationType = Proto.MessageAssociation.Types.AssociationType;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M8 part F3: group status (wrapping, <c>is_group_status</c> meta, retry flag), status mentions, message association (album, image poll, HD copy,
    /// parent ack wait), the poll option image hash and the <c>type</c> attribute of the message stanza.
    /// Golden data (<c>TestData/f3-golden.json</c>) was produced by running the upstream Baileys <c>Utils/group-status.ts</c> unchanged in node 22
    /// (<c>--experimental-strip-types</c>, stubs for <c>protococktail</c> and <c>@hapi/boom</c>) and the verbatim <c>normalizeMessageContent</c>,
    /// <c>getMessageType</c>, <c>getMediaType</c> and the poll option hash expression of <c>generateWAMessageContent</c>. The expected protos are parsed from
    /// that JSON, so the comparison is field by field. Stanza tests run the real socket over the fake transport and server.
    /// </summary>
    public class M8PartF3Tests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        private static readonly JsonNode Golden = JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "f3-golden.json")))!;

        private const string MePn = "27000000001:3@s.whatsapp.net";
        private const string MeLid = "9000000001:3@lid";
        private const string PeerLid = "150641817182376@lid";
        private const string Group = "120363000000000001@g.us";
        private const string Status = "status@broadcast";

        private static Message Parse(JsonNode? node) => JsonParser.Default.Parse<Message>(node!.ToJsonString());

        private static IEnumerable<string> Names(string section) => Golden[section]!.AsObject().Select(p => p.Key);

        // ------------------------------------------------------------------ rig

        private sealed class CapturingLogger : ILogger
        {
            public System.Collections.Concurrent.ConcurrentQueue<string> Warnings { get; } = new();
            public LogLevel Level { get; set; } = LogLevel.Fatal;
            public void Warn(object? obj, string message) => Warnings.Enqueue(message);
            public System.Collections.Concurrent.ConcurrentQueue<string> Errors { get; } = new();
            public void Warn(string message) => Warnings.Enqueue(message);
            public void Debug(object? obj, string message) { }
            public void Debug(string message) { }
            public void Error(Exception ex, string message) => Errors.Enqueue(message + ": " + ex);
            public void Error(object? obj, string message) => Errors.Enqueue(message);
            public void Error(string message) => Errors.Enqueue(message);
            public void Info(object? obj, string message) { }
            public void Info(string message) { }
            public void Raw(object obj, string message) { }
            public void Trace(object? obj, string message) { }
            public void Trace(string message) { }
        }

        private sealed class TestSocket : WASocket
        {
            public int Uploads;

            public TestSocket(SocketConfig config) : base(config) { }

            protected override Task<MediaUploadResult> WaUploadToServer(Stream stream, MediaUploadOptions options)
            {
                Interlocked.Increment(ref Uploads);
                return Task.FromResult(new MediaUploadResult { Url = "https://mmg.whatsapp.net/v/t/x", DirectPath = "/v/t/x", Handle = "HANDLE-1" });
            }

            public Task Inject(string jid, Party party) => Repository.InjectE2ESessionAsync(jid, party.Bundle());
            public int PendingCount => PendingAcks.Count;
            public bool IsPending(string jid, string id) => PendingAcks.TryGet(PendingMessageAcks.Key(jid, id), out _);
            public MessageRetryManager Retries => RetryManager;
        }

        private sealed class Rig : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public FakeWaServer Server { get; }
            public InMemorySignalKeyStore Keys { get; } = new();
            public FakeTimeProvider Time { get; } = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
            public CapturingLogger Log { get; } = new();
            public TestSocket Socket { get; }
            private readonly SocketConfig config;

            public Rig(bool fakeTime = false)
            {
                Server = new FakeWaServer(Transport);
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                creds.Account = new BaileysCSharp.Core.Auth.Account { Details = [1], AccountSignature = [2], AccountSignatureKey = [3], DeviceSignature = [4] };
                var group = new GroupMetadataModel { ID = Group, AddressingMode = "lid", Participants = [new GroupParticipantModel { ID = PeerLid }] };
                config = new SocketConfig
                {
                    SessionName = "m8f3-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = Keys },
                    Logger = Log,
                    TransportFactory = () => Transport,
                    NoiseCertificateRoot = Server.Root,
                    DefaultQueryTimeoutMs = 5000,
                    CachedGroupMetadata = (jid, _) => jid == Group
                        ? Task.FromResult<GroupMetadataModel?>(group)
                        : throw new InvalidOperationException("no group metadata for " + jid),
                };
                if (fakeTime) config.TimeProvider = Time;
                Socket = new TestSocket(config);
                // my own account has no other devices: a group send looks my account up too
                Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("9000000001", [])]).GetAwaiter().GetResult();
            }

            public async Task ConnectAsync()
            {
                var connect = Socket.ConnectAsync();
                var handshake = Server.HandshakeAsync();
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
            }

            /// <summary>A connected rig with a session and a device list for the peer, who is also the only group member.</summary>
            public static async Task<Rig> ConnectedAsync(bool fakeTime = false)
            {
                var rig = new Rig(fakeTime);
                await rig.ConnectAsync();
                await rig.Cache("150641817182376", "lid", 0);
                await rig.Socket.Inject("150641817182376@lid", Party.Create());
                return rig;
            }

            /// <summary>The own account devices for a 1:1 send (the sender identity is looked up like any other user).</summary>
            public async Task WithOwnDevice()
            {
                await Cache("9000000001", "lid", 0);
                await Socket.Inject("9000000001@lid", Party.Create());
            }

            public Task Cache(string user, string server, params uint[] devices)
                => Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>(user,
                    devices.Select(d => new FullJid { User = user, Device = d, Server = server }).ToArray())]);

            public BinaryNode Stanza(string id, Func<BinaryNode, bool>? extra = null)
                => Server.WaitFor(n => n.tag == "message" && n.getattr("id") == id && (extra == null || extra(n)), "the stanza of " + id);

            public BinaryNode StanzaTo(string to, Func<BinaryNode, bool>? extra = null)
                => Server.WaitFor(n => n.tag == "message" && n.getattr("to") == to && (extra == null || extra(n)), "a stanza to " + to);

            public void Ack(string jid, string id, string? error = null)
            {
                var ack = new BinaryNode("ack") { attrs = new() { ["class"] = "message", ["from"] = jid, ["id"] = id } };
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
        private static BinaryNode? Child(BinaryNode node, string tag) => Children(node).FirstOrDefault(c => c.tag == tag);
        private static BinaryNode[] Metas(BinaryNode node) => Children(node).Where(c => c.tag == "meta").ToArray();
        private static string Attrs(BinaryNode node) => string.Join(",", node.attrs.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Key + "=" + a.Value));
        private static string EncAttr(BinaryNode stanza, string name) => Children(stanza).First(c => c.tag == "enc").getattr(name) ?? "";

        private static MessageGenerationOptionsFromContent Opts(Action<MessageGenerationOptionsFromContent>? configure = null)
        {
            var options = new MessageGenerationOptionsFromContent();
            configure?.Invoke(options);
            return options;
        }

        private static byte[] Png()
        {
            using var bitmap = new SKBitmap(8, 8);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        private static ImageMessageContent Image(Action<ImageMessageContent>? configure = null)
        {
            var content = new ImageMessageContent { Image = new MemoryStream(Png()), Caption = "cap" };
            configure?.Invoke(content);
            return content;
        }

        private static TextMessageContent Text(string text = "hello") => new() { Text = text, DisableLinkPreview = true };

        private static PollMessageContent Poll(int selectable = 1) => new() { Name = "q", Values = ["a", "b"], SelectableCount = selectable };

        private static MessageKey Key(string id, string jid = Group, bool? fromMe = null)
        {
            var key = new MessageKey { Id = id, RemoteJid = jid };
            if (fromMe != null) key.FromMe = fromMe.Value;
            return key;
        }

        // ================================================================== 1. group status helpers against upstream

        [TestCaseSource(nameof(CaseNames))]
        public void Wrap_MatchesUpstream(string name)
        {
            var input = Parse(Golden["cases"]![name]);
            var before = input.Clone();
            var wrapped = GroupStatusUtil.WrapGroupStatusMessage(input);

            Assert.That(wrapped, Is.EqualTo(Parse(Golden["wrap"]![name])), name);
            Assert.That(input, Is.EqualTo(before), "the argument is not modified");
        }

        [TestCaseSource(nameof(CaseNames))]
        public void IsGroupStatusAddon_AndWrapperCheck_MatchUpstream(string name)
        {
            var input = Parse(Golden["cases"]![name]);
            Assert.That(GroupStatusUtil.IsGroupStatusAddon(input), Is.EqualTo(Golden["addon"]![name]!.GetValue<bool>()), name);
            Assert.That(GroupStatusUtil.HasGroupStatusWrapper(input), Is.EqualTo(Golden["hasWrapper"]![name]!.GetValue<bool>()), name);
        }

        private static IEnumerable<string> CaseNames() => Names("cases");

        [Test]
        public void Wrap_ReturnsAnAddonUnchanged_AndDoesNotWrapTwice()
        {
            var reaction = Parse(Golden["cases"]!["reaction"]);
            Assert.That(GroupStatusUtil.WrapGroupStatusMessage(reaction), Is.SameAs(reaction));

            var wrapped = GroupStatusUtil.WrapGroupStatusMessage(Parse(Golden["cases"]!["image"]));
            Assert.That(GroupStatusUtil.WrapGroupStatusMessage(wrapped), Is.SameAs(wrapped));
            Assert.That(wrapped.MessageContextInfo, Is.Null);
        }

        [Test]
        public void StatusMention_MatchesUpstream()
        {
            var key = new MessageKey { RemoteJid = Status, FromMe = true, Id = "STATUS1" };
            Assert.That(GroupStatusUtil.GenerateStatusMentionMessage(key, "120363000000000001@g.us"), Is.EqualTo(Parse(Golden["mention"]!["group"])));
            Assert.That(GroupStatusUtil.GenerateStatusMentionMessage(key, "27123456789@s.whatsapp.net"), Is.EqualTo(Parse(Golden["mention"]!["user"])));
            Assert.That(GroupStatusUtil.GenerateStatusMentionMessage(key, PeerLid), Is.EqualTo(Parse(Golden["mention"]!["lid"])));

            foreach (var (target, attrs) in Golden["mentionMeta"]!.AsObject())
            {
                Assert.That(GroupStatusUtil.GetStatusMentionMetaAttrs(target), Is.EquivalentTo(attrs!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>())), target);
            }

            var group = GroupStatusUtil.GetStatusMention(Parse(Golden["mention"]!["group"]))!;
            Assert.That((group.StatusId, group.IsGroupMention, group.StatusKey!.Id), Is.EqualTo(("STATUS1", true, "STATUS1")));
            Assert.That(Golden["getMention"]!["group"]!["isGroupMention"]!.GetValue<bool>(), Is.True);
            var user = GroupStatusUtil.GetStatusMention(Parse(Golden["mention"]!["user"]))!;
            Assert.That((user.StatusId, user.IsGroupMention), Is.EqualTo(("STATUS1", false)));
            Assert.That(GroupStatusUtil.GetStatusMention(new Message { Conversation = "x" }), Is.Null);
            Assert.That(GroupStatusUtil.GetStatusMention(null), Is.Null);
            Assert.That(Golden["maxStatusMentions"]!.GetValue<int>(), Is.EqualTo(GroupStatusUtil.MaxStatusMentions));
        }

        [Test]
        public void StatusMention_NeedsTheStatusId()
        {
            var ex = Assert.Throws<Boom>(() => GroupStatusUtil.GenerateStatusMentionMessage(new MessageKey { RemoteJid = Status }, Group))!;
            Assert.That(ex.Message, Is.EqualTo(Golden["mention"]!["noIdError"]!.GetValue<string>()));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
        }

        [Test]
        public void IsGroupStatusMessage_ChecksTheFlagAndTheWrapper()
        {
            Assert.That(GroupStatusUtil.IsGroupStatusMessage(new WebMessageInfo { Message = new Message { Conversation = "x" } }), Is.False);
            Assert.That(GroupStatusUtil.IsGroupStatusMessage(new WebMessageInfo { IsGroupStatus = true, Message = new Message { ReactionMessage = new Message.Types.ReactionMessage() } }), Is.True);
            Assert.That(GroupStatusUtil.IsGroupStatusMessage(new WebMessageInfo { Message = GroupStatusUtil.WrapGroupStatusMessage(new Message { Conversation = "x" }) }), Is.True);
            Assert.That(new WebMessageInfo { IsGroupStatus = true }.ToByteArray(), Is.Empty, "the flag is not part of the protobuf");
        }

        // ================================================================== 2. poll option hash against upstream

        [TestCaseSource(nameof(HashIndexes))]
        public void OptionHash_MatchesUpstream(int index)
        {
            var vector = Golden["optionHash"]![index]!;
            var imageHash = Convert.FromHexString(vector["imageHashHex"]!.GetValue<string>());
            Assert.That(PollMessageUtil.ComputeOptionHash(vector["name"]!.GetValue<string>(), imageHash), Is.EqualTo(vector["optionHash"]!.GetValue<string>()));
        }

        private static IEnumerable<int> HashIndexes() => Enumerable.Range(0, 5);

        [Test]
        public void ImagePoll_BuildsV3WithHashesAndTheImageContentType()
        {
            var hashes = Enumerable.Range(0, 2).Select(i => Convert.FromHexString(Golden["optionHash"]![i]!["imageHashHex"]!.GetValue<string>())).ToList();
            var m = PollMessageUtil.BuildPoll("Colours", ["Red", "Green"], 2, PollMessageContentType.Image, hashes, null, false);

            Assert.That(m.PollCreationMessage, Is.Null, "an image poll is v3 even when it selects several");
            Assert.That(m.PollCreationMessageV3.PollContentType, Is.EqualTo(Message.Types.PollContentType.Image));
            Assert.That(m.PollCreationMessageV3.SelectableOptionsCount, Is.EqualTo(2u));
            Assert.That(m.PollCreationMessageV3.Options.Select(o => o.OptionName), Is.EqualTo(new[] { "Red", "Green" }));
            Assert.That(m.PollCreationMessageV3.Options.Select(o => o.OptionHash), Is.EqualTo(new[] { Golden["optionHash"]![0]!["optionHash"]!.GetValue<string>(), Golden["optionHash"]![1]!["optionHash"]!.GetValue<string>() }));
            Assert.That(m.MessageContextInfo.MessageSecret.Length, Is.EqualTo(32));
        }

        [Test]
        public void Poll_PicksTheVersionAndContentTypeAsUpstream()
        {
            Assert.That(PollMessageUtil.BuildPoll("q", ["a", "b"], 1, null, null, null, false).PollCreationMessageV3, Is.Not.Null);
            var multi = PollMessageUtil.BuildPoll("q", ["a", "b"], 2, null, null, null, false);
            Assert.That(multi.PollCreationMessage, Is.Not.Null);
            Assert.That(multi.PollCreationMessage.HasPollContentType, Is.False, "no content type unless one is given");
            Assert.That(PollMessageUtil.BuildPoll("q", ["a", "b"], 2, PollMessageContentType.Text, null, null, false).PollCreationMessage.PollContentType, Is.EqualTo(Message.Types.PollContentType.Text));
            Assert.That(PollMessageUtil.BuildPoll("q", ["a", "b"], 2, null, null, null, true).PollCreationMessageV2, Is.Not.Null);

            var secret = new byte[32]; secret[0] = 7;
            Assert.That(PollMessageUtil.BuildPoll("q", ["a"], 1, null, null, secret, false).MessageContextInfo.MessageSecret.ToByteArray(), Is.EqualTo(secret));
        }

        [Test]
        public void Poll_Validation_ThrowsTheUpstreamErrors()
        {
            var ex = Assert.Throws<Boom>(() => PollMessageUtil.BuildPoll("q", ["a", "b"], 3, null, null, null, false))!;
            Assert.That(ex.Message, Is.EqualTo("poll.selectableCount in poll should be >= 0 and <= 2"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
            Assert.That(Assert.Throws<Boom>(() => PollMessageUtil.BuildPoll("q", ["a"], -1, null, null, null, false))!.Message, Does.StartWith("poll.selectableCount"));

            var good = new byte[32];
            const string digest = "Provide one SHA-256 image digest per image poll option";
            Assert.That(Assert.Throws<Boom>(() => PollMessageUtil.BuildPoll("q", ["a", "b"], 1, PollMessageContentType.Image, null, null, false))!.Message, Is.EqualTo(digest), "an image poll needs its hashes");
            Assert.That(Assert.Throws<Boom>(() => PollMessageUtil.BuildPoll("q", ["a", "b"], 1, PollMessageContentType.Image, [good], null, false))!.Message, Is.EqualTo(digest), "one hash per option");
            Assert.That(Assert.Throws<Boom>(() => PollMessageUtil.BuildPoll("q", ["a", "b"], 1, PollMessageContentType.Image, [good, new byte[31]], null, false))!.Message, Is.EqualTo(digest), "32 bytes each");
            Assert.That(Assert.Throws<Boom>(() => PollMessageUtil.BuildPoll("q", ["a", "b"], 1, null, [good, good], null, false))!.Message, Is.EqualTo(digest), "hashes need the image content type");
            Assert.That(Assert.Throws<Boom>(() => PollMessageUtil.BuildPoll("q", ["a", "b"], 1, PollMessageContentType.Text, [good, good], null, false))!.Message, Is.EqualTo(digest));
        }

        // ================================================================== 3. message type against upstream

        [TestCaseSource(nameof(TypeNames))]
        public void MessageType_MatchesUpstream(string name)
        {
            var message = Parse(Golden["typeCases"]![name]);
            var expected = Golden["messageType"]![name]!;
            Assert.That(MessageStanzaUtil.GetMessageType(message), Is.EqualTo(expected["type"]!.GetValue<string>()), name);
            Assert.That(MessageStanzaUtil.GetMediaType(MessageStanzaUtil.MediaTypeContent(message)) ?? "", Is.EqualTo(expected["media"]!.GetValue<string>()), name + " media type");
        }

        private static IEnumerable<string> TypeNames() => Names("typeCases");

        [Test]
        public void MessageType_OfNull_IsText() => Assert.That(MessageStanzaUtil.GetMessageType(null), Is.EqualTo("text"));

        [Test]
        public void Normalize_SeesThroughTheNewWrappers_AndTheContentTypeOfAPollImageIsTheChilds()
        {
            var child = new Message.Types.ImageMessage { Caption = "c" };
            foreach (var wrapper in new Func<Message, Message>[]
                     {
                         inner => new Message { AssociatedChildMessage = new Message.Types.FutureProofMessage { Message = inner } },
                         inner => new Message { PollCreationOptionImageMessage = new Message.Types.FutureProofMessage { Message = inner } },
                         inner => new Message { GroupStatusMessage = new Message.Types.FutureProofMessage { Message = inner } },
                         inner => new Message { GroupStatusMessageV2 = new Message.Types.FutureProofMessage { Message = inner } },
                     })
            {
                Assert.That(MessageUtil.NormalizeMessageContent(wrapper(new Message { ImageMessage = child }))!.ImageMessage, Is.SameAs(child));
            }

            var pollImage = new Message { PollCreationOptionImageMessage = new Message.Types.FutureProofMessage { Message = new Message { ImageMessage = child } } };
            Assert.That(MessageUtil.GetContentType(pollImage)!.Name, Is.EqualTo("ImageMessage"));
            Assert.That(MessageUtil.NormalizeMessageContent(new Message { AssociatedChildMessage = new Message.Types.FutureProofMessage() }), Is.Null, "a wrapper without content normalizes to nothing");
        }

        // ================================================================== 4. validation

        private static Boom Throws(Func<object?> action) => Assert.Throws<Boom>(() => action())!;

        [Test]
        public void Association_BothAssociationAndAlbumParentKey_Throws()
        {
            var content = Image(i => { i.Association = new MessageAssociationOptions("MEDIA_ALBUM", Key("P")); i.AlbumParentKey = Key("P"); });
            var ex = Throws(() => MessageAssociationUtil.Resolve(content, Group));
            Assert.That(ex.Message, Is.EqualTo("Use either association or albumParentKey"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
        }

        [Test]
        public void Association_UnknownType_Throws_AndHdIsNotANameOfItsOwn()
        {
            Assert.That(Throws(() => MessageAssociationUtil.Resolve(Image(i => i.Association = new MessageAssociationOptions("NOPE", Key("P"))), Group)).Message, Is.EqualTo("Unknown association type NOPE"));
            Assert.That(Throws(() => MessageAssociationUtil.Resolve(Image(i => i.Association = new MessageAssociationOptions("media_poll", Key("P"))), Group)).Message, Is.EqualTo("Unknown association type media_poll"), "names are case sensitive");
            Assert.That(MessageAssociationTypes.TryGet("HD", out _), Is.False);
        }

        [Test]
        public void Association_ChecksTheContentKind()
        {
            var video = new VideoMessageContent();
            var audio = new AudioMessageContent();
            string Fail(IAnyMessageContent content, string type)
            {
                ((Core.Types.Sending.Interfaces.IAssociable)content).Association = new MessageAssociationOptions(type, Key("P"));
                return Throws(() => MessageAssociationUtil.Resolve(content, Group)).Message;
            }

            Assert.That(Fail(audio, "HD"), Is.EqualTo("Association type HD requires image or video content"));
            Assert.That(Fail(video, "MEDIA_POLL"), Is.EqualTo("Association type MEDIA_POLL requires image content"));
            Assert.That(Fail(video, "HD_IMAGE_DUAL_UPLOAD"), Is.EqualTo("Association type HD_IMAGE_DUAL_UPLOAD requires image content"));
            Assert.That(Fail(video, "ORIGINAL_IMAGE_DUAL_UPLOAD"), Is.EqualTo("Association type ORIGINAL_IMAGE_DUAL_UPLOAD requires image content"));
            Assert.That(Fail(Image(), "HD_VIDEO_DUAL_UPLOAD"), Is.EqualTo("Association type HD_VIDEO_DUAL_UPLOAD requires video content"));
            Assert.That(Fail(Image(), "HEVC_VIDEO_DUAL_UPLOAD"), Is.EqualTo("Association type HEVC_VIDEO_DUAL_UPLOAD requires video content"));
            Assert.That(Fail(Image(), "STREAMED_HD_VIDEO_DUAL_UPLOAD"), Is.EqualTo("Association type STREAMED_HD_VIDEO_DUAL_UPLOAD requires video content"));
            Assert.That(Fail(audio, "MEDIA_POLL"), Is.EqualTo("Association type MEDIA_POLL requires image content"));
        }

        [Test]
        public void Association_ResolvesTheTypeAndHdShortcut()
        {
            var parent = Key("P");
            var image = MessageAssociationUtil.Resolve(Image(i => i.Association = new MessageAssociationOptions("HD", parent)), Group)!;
            Assert.That((image.Type, image.ParentKey, image.IsAlbumParentKey), Is.EqualTo((AssociationType.HdImageDualUpload, parent, false)));

            var video = MessageAssociationUtil.Resolve(new VideoMessageContent { Association = new MessageAssociationOptions("HD", parent) }, Group)!;
            Assert.That(video.Type, Is.EqualTo(AssociationType.HdVideoDualUpload));

            Assert.That(MessageAssociationUtil.Resolve(new VideoMessageContent { Association = new MessageAssociationOptions("HEVC_VIDEO_DUAL_UPLOAD", parent) }, Group)!.Type, Is.EqualTo(AssociationType.HevcVideoDualUpload));
            Assert.That(MessageAssociationUtil.Resolve(Image(i => i.Association = new MessageAssociationOptions("MEDIA_POLL", parent)), Group)!.Type, Is.EqualTo(AssociationType.MediaPoll));
            Assert.That(MessageAssociationUtil.Resolve(Image(i => i.Association = new MessageAssociationOptions("ORIGINAL_IMAGE_DUAL_UPLOAD", parent)), Group)!.Type, Is.EqualTo(AssociationType.OriginalImageDualUpload));
            Assert.That(MessageAssociationUtil.Resolve(new AudioMessageContent { Association = new MessageAssociationOptions("MEDIA_ALBUM", parent) }, Group)!.Type, Is.EqualTo(AssociationType.MediaAlbum), "pass-through types fit any media");
            Assert.That(MessageAssociationUtil.Resolve(new AudioMessageContent { Association = new MessageAssociationOptions("BOT_PLUGIN", parent) }, Group)!.Type, Is.EqualTo(AssociationType.BotPlugin));

            var album = MessageAssociationUtil.Resolve(Image(i => i.AlbumParentKey = parent), Group)!;
            Assert.That((album.Type, album.IsAlbumParentKey), Is.EqualTo((AssociationType.MediaAlbum, true)));
            Assert.That(MessageAssociationUtil.Resolve(Image(), Group), Is.Null);
            Assert.That(MessageAssociationUtil.Resolve(Text(), Group), Is.Null, "text cannot be associated");
        }

        [Test]
        public void Association_Types_MatchTheUpstreamTable()
        {
            var upstream = new Dictionary<string, int>
            {
                ["UNKNOWN"] = 0, ["MEDIA_ALBUM"] = 1, ["BOT_PLUGIN"] = 2, ["EVENT_COVER_IMAGE"] = 3, ["STATUS_POLL"] = 4, ["HD_VIDEO_DUAL_UPLOAD"] = 5,
                ["STATUS_EXTERNAL_RESHARE"] = 6, ["MEDIA_POLL"] = 7, ["STATUS_ADD_YOURS"] = 8, ["STATUS_NOTIFICATION"] = 9, ["HD_IMAGE_DUAL_UPLOAD"] = 10,
                ["STICKER_ANNOTATION"] = 11, ["MOTION_PHOTO"] = 12, ["STATUS_LINK_ACTION"] = 13, ["VIEW_ALL_REPLIES"] = 14, ["STATUS_ADD_YOURS_AI_IMAGINE"] = 15,
                ["STATUS_QUESTION"] = 16, ["STATUS_ADD_YOURS_DIWALI"] = 17, ["STATUS_REACTION"] = 18, ["HEVC_VIDEO_DUAL_UPLOAD"] = 19, ["POLL_ADD_OPTION"] = 20,
                ["AV1_VIDEO_DUAL_UPLOAD"] = 21, ["STREAMED_HD_VIDEO_DUAL_UPLOAD"] = 22, ["ORIGINAL_VIDEO_DUAL_UPLOAD"] = 23, ["ORIGINAL_IMAGE_DUAL_UPLOAD"] = 24,
                ["STREAMED_HEVC_VIDEO_DUAL_UPLOAD"] = 25,
            };
            Assert.That(MessageAssociationTypes.All.ToDictionary(p => p.Key, p => (int)p.Value), Is.EquivalentTo(upstream));
        }

        [Test]
        public void Association_HdRestrictions()
        {
            var parent = Key("P");
            Assert.That(Throws(() => MessageAssociationUtil.Resolve(Image(i => { i.Association = new MessageAssociationOptions("HD", parent); i.Edit = Key("E"); }), Group)).Message,
                Is.EqualTo("Association type HD requires a regular image"), "an edit");
            Assert.That(Throws(() => MessageAssociationUtil.Resolve(Image(i => i.Association = new MessageAssociationOptions("HD", parent)), "12345@broadcast")).Message,
                Is.EqualTo("Association type HD requires a regular image"), "a broadcast");
            Assert.That(Throws(() => MessageAssociationUtil.Resolve(Image(i => i.Association = new MessageAssociationOptions("HD_IMAGE_DUAL_UPLOAD", parent)), Status)).Message,
                Is.EqualTo("Association type HD_IMAGE_DUAL_UPLOAD requires a regular image"), "a status");
            Assert.That(Throws(() => MessageAssociationUtil.Resolve(new VideoMessageContent { GifPlayback = true, Association = new MessageAssociationOptions("HD", parent) }, Group)).Message,
                Is.EqualTo("Association type HD requires a regular video"), "a gif");
            Assert.That(Throws(() => MessageAssociationUtil.Resolve(new VideoMessageContent { GifPlayback = true, Association = new MessageAssociationOptions("HEVC_VIDEO_DUAL_UPLOAD", parent) }, Group)).Message,
                Is.EqualTo("Association type HEVC_VIDEO_DUAL_UPLOAD requires a regular video"));

            // other association types are not restricted
            Assert.That(MessageAssociationUtil.Resolve(Image(i => { i.Association = new MessageAssociationOptions("MEDIA_POLL", parent); }), Status), Is.Not.Null);
        }

        [Test]
        public void Association_NeedsAParent()
        {
            var ex = Throws(() => MessageAssociationUtil.Resolve(Image(i => i.Association = new MessageAssociationOptions { Type = "MEDIA_POLL" }), Group));
            Assert.That(ex.Message, Is.EqualTo("Association type MEDIA_POLL requires the key of the parent message"));
        }

        [Test]
        public async Task SendMessage_AssociationErrors_AreRaisedBeforeAnythingIsUploaded()
        {
            using var rig = await Rig.ConnectedAsync();
            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendMessage(Group, Image(i => { i.Association = new MessageAssociationOptions("MEDIA_ALBUM", Key("P")); i.AlbumParentKey = Key("P"); })))!;
            Assert.That(ex.Message, Is.EqualTo("Use either association or albumParentKey"));
            Assert.ThrowsAsync<Boom>(() => rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("HD_VIDEO_DUAL_UPLOAD", Key("P")))));
            Assert.That(rig.Socket.Uploads, Is.Zero);
            Assert.That(rig.Server.Count(n => n.tag == "message"), Is.Zero);
        }

        [Test]
        public async Task SendMessage_GroupStatusOutsideAGroup_Throws()
        {
            using var rig = await Rig.ConnectedAsync();
            foreach (var jid in new[] { "27123456789@s.whatsapp.net", PeerLid, Status })
            {
                var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendMessage(jid, Text(), Opts(o => o.GroupStatus = true)))!;
                Assert.That(ex.Message, Is.EqualTo("Group statuses can only be sent to a group"), jid);
                Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
            }

            var generated = Assert.Throws<Boom>(() => MessageUtil.GenerateWAMessageFromContent(PeerLid, new Message { Conversation = "x" }, new MessageGenerationOptions(null) { GroupStatus = true, UserJid = MePn }))!;
            Assert.That(generated.Message, Is.EqualTo("Group statuses can only be sent to a group"));
            Assert.That(rig.Server.Count(n => n.tag == "message"), Is.Zero);
        }

        [Test]
        public async Task SendMessage_StatusMentionValidation()
        {
            using var rig = await Rig.ConnectedAsync();
            string Err(string jid, params string[] mentions) => Assert.ThrowsAsync<Boom>(() => rig.Socket.SendMessage(jid, Text(), Opts(o => o.StatusMentions = mentions.ToList())))!.Message;

            Assert.That(Err(Group, PeerLid), Is.EqualTo("Status mentions can only be sent with a status@broadcast status"));
            Assert.That(Err(PeerLid, PeerLid), Is.EqualTo("Status mentions can only be sent with a status@broadcast status"));
            Assert.That(Err(Status, PeerLid, "123@newsletter", "x@bot"), Is.EqualTo("Status mentions must be user or group JIDs: 123@newsletter, x@bot"));
            Assert.That(Err(Status, "1@lid", "2@lid", "3@lid", "4@lid", "5@lid", "6@lid"), Is.EqualTo("A status can mention at most 5 users or groups"));
            Assert.That(rig.Server.Count(n => n.tag == "message"), Is.Zero);
        }

        // ================================================================== 5. group status stanzas

        [Test]
        public async Task GroupStatus_Text_IsWrapped_FlaggedAndSentWithTheMeta()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Group, Text("status text"), Opts(o => o.GroupStatus = true)))!;

            var inner = sent.Message.GroupStatusMessageV2.Message;
            Assert.That(inner.ExtendedTextMessage.Text, Is.EqualTo("status text"));
            Assert.That(inner.ExtendedTextMessage.ContextInfo.IsGroupStatus, Is.True);
            Assert.That(sent.IsGroupStatus, Is.True);
            Assert.That(GroupStatusUtil.IsGroupStatusMessage(sent), Is.True);

            var stanza = rig.Stanza(sent.Key.Id);
            Assert.That(Metas(stanza).Select(Attrs), Is.EqualTo(new[] { "is_group_status=true" }));
            Assert.That(stanza.getattr("type"), Is.EqualTo("text"));
            Assert.That(stanza.getattr("to"), Is.EqualTo(Group));
            Assert.That(Child(stanza, "enc")!.getattr("type"), Is.EqualTo("skmsg"));
        }

        [Test]
        public async Task GroupStatus_Image_KeepsTheMediaTypeAndIsTypedMedia()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Group, Image(), Opts(o => o.GroupStatus = true)))!;

            Assert.That(sent.Message.GroupStatusMessageV2.Message.ImageMessage.ContextInfo.IsGroupStatus, Is.True);
            Assert.That(sent.Message.GroupStatusMessageV2.Message.ImageMessage.Caption, Is.EqualTo("cap"));
            var stanza = rig.Stanza(sent.Key.Id);
            Assert.That(stanza.getattr("type"), Is.EqualTo("media"), "the type looks through the wrapper");
            Assert.That(Metas(stanza).Select(Attrs), Is.EqualTo(new[] { "is_group_status=true" }));
            // upstream reads the media type of the unwrapped message only: a wrapped status has none on its enc
            Assert.That(EncAttr(stanza, "mediatype"), Is.EqualTo(""));
        }

        [Test]
        public async Task GroupStatus_Poll_PutsTheFlagOnTheFirstMeta()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Group, Poll(), Opts(o => o.GroupStatus = true)))!;

            Assert.That(sent.Message.GroupStatusMessageV2.Message.PollCreationMessageV3.ContextInfo.IsGroupStatus, Is.True);
            Assert.That(sent.Message.MessageContextInfo.MessageSecret.Length, Is.EqualTo(32), "the message secret stays on the outer message");
            var stanza = rig.Stanza(sent.Key.Id);
            Assert.That(stanza.getattr("type"), Is.EqualTo("poll"));
            Assert.That(Metas(stanza).Select(Attrs), Is.EqualTo(new[] { "is_group_status=true,polltype=creation" }), "one meta node");
        }

        [Test]
        public async Task GroupStatus_Addons_AreNotWrapped_ButStillFlagged()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Group, new ReactMessageContent { Key = Key("STATUSPOST", Group, false), ReactText = "x" }, Opts(o => o.GroupStatus = true)))!;

            Assert.That(sent.Message.GroupStatusMessageV2, Is.Null);
            Assert.That(sent.Message.ReactionMessage.Text, Is.EqualTo("x"));
            Assert.That(sent.IsGroupStatus, Is.False, "an addon is not a post");
            var stanza = rig.Stanza(sent.Key.Id);
            Assert.That(Metas(stanza).Select(Attrs), Is.EqualTo(new[] { "is_group_status=true" }));
            Assert.That(stanza.getattr("type"), Is.EqualTo("reaction"));
            Assert.That(EncAttr(stanza, "decrypt-fail"), Is.EqualTo("hide"));
        }

        [Test]
        public async Task GroupSend_WithoutTheOption_HasNoMeta_AndFlagsNothing()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Group, Text()))!;
            Assert.That(sent.IsGroupStatus, Is.False);
            Assert.That(sent.Message.GroupStatusMessageV2, Is.Null);
            Assert.That(Metas(rig.Stanza(sent.Key.Id)), Is.Empty);
        }

        [Test]
        public async Task GroupStatus_AnAlreadyWrappedPost_IsNotWrappedAgain_AndTheWrapperAloneMarksTheStanza()
        {
            using var rig = await Rig.ConnectedAsync();
            var wrapped = GroupStatusUtil.WrapGroupStatusMessage(new Message { Conversation = "x" });

            await rig.Socket.RelayMessage(Group, wrapped, new MessageRelayOptions { MessageID = "W1" });
            Assert.That(Metas(rig.Stanza("W1")).Select(Attrs), Is.EqualTo(new[] { "is_group_status=true" }));

            var info = MessageUtil.GenerateWAMessageFromContent(Group, wrapped, new MessageGenerationOptions(null) { GroupStatus = true, UserJid = MePn });
            Assert.That(info.Message, Is.EqualTo(wrapped));
            Assert.That(info.IsGroupStatus, Is.True);
        }

        // ------------------------------------------------------------------ retries carry the flag

        private static BinaryNode RetryReceipt(string from, string participant, string id, Party device)
        {
            var bundle = device.Bundle();
            static byte[] Id(uint value) => [(byte)(value >> 16), (byte)(value >> 8), (byte)value];
            var keys = new BinaryNode("keys",
                new BinaryNode("type", Constants.KEY_BUNDLE_TYPE),
                new BinaryNode("identity", bundle.IdentityKey[1..]),
                new BinaryNode("skey", new BinaryNode("id", Id(bundle.SignedPreKey.KeyId)), new BinaryNode("value", bundle.SignedPreKey.Public[1..]), new BinaryNode("signature", bundle.SignedPreKey.Signature)),
                new BinaryNode("key", new BinaryNode("id", Id(bundle.PreKey.KeyId)), new BinaryNode("value", bundle.PreKey.Public[1..])));
            var regId = bundle.RegistrationId;
            return new BinaryNode("receipt",
                new BinaryNode("retry") { attrs = { ["count"] = "1" } },
                new BinaryNode("registration", new[] { (byte)(regId >> 24), (byte)(regId >> 16), (byte)(regId >> 8), (byte)regId }),
                keys)
            { attrs = { ["from"] = from, ["participant"] = participant, ["id"] = id, ["type"] = "retry", ["t"] = "1800000100" } };
        }

        private static async Task<BinaryNode> RetryOf(Rig rig, string id)
        {
            const string device = "150641817182376:2@lid";
            rig.Server.Send(RetryReceipt(Group, device, id, Party.Create()));
            return await Task.Run(() => rig.Server.WaitFor(n => n.tag == "message" && n.getattr("id") == id && n.getattr("participant") == device, "the retry resend of " + id));
        }

        [Test]
        public async Task Retry_OfAGroupStatusPost_CarriesTheFlagAgain()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Group, Text(), Opts(o => o.GroupStatus = true)))!;
            rig.Stanza(sent.Key.Id);
            Assert.That(rig.Socket.Retries.GetRecentMessage(Group, sent.Key.Id)!.GroupStatus, Is.True);
            Assert.That(rig.Socket.Retries.IsGroupStatusMessage(Group, sent.Key.Id), Is.True);

            var resend = await RetryOf(rig, sent.Key.Id);
            Assert.That(Metas(resend).Select(Attrs), Is.EqualTo(new[] { "is_group_status=true" }));
            Assert.That(resend.getattr("to"), Is.EqualTo(Group));
            Assert.That(resend.getattr("type"), Is.EqualTo("text"));
            Assert.That(Child(resend, "enc")!.getattr("count"), Is.EqualTo("1"));
        }

        [Test]
        public async Task Retry_OfAnAddonSentToAGroupStatus_CarriesTheFlag_EvenThoughItIsNotWrapped()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Group, new ReactMessageContent { Key = Key("STATUSPOST", Group, false), ReactText = "x" }, Opts(o => o.GroupStatus = true)))!;
            rig.Stanza(sent.Key.Id);

            var resend = await RetryOf(rig, sent.Key.Id);
            Assert.That(Metas(resend).Select(Attrs), Is.EqualTo(new[] { "is_group_status=true" }));
            Assert.That(resend.getattr("type"), Is.EqualTo("reaction"));
        }

        [Test]
        public async Task Retry_OfAnOrdinaryGroupMessage_HasNoFlag()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Group, Text()))!;
            rig.Stanza(sent.Key.Id);
            Assert.That(rig.Socket.Retries.IsGroupStatusMessage(Group, sent.Key.Id), Is.False);

            var resend = await RetryOf(rig, sent.Key.Id);
            Assert.That(Metas(resend), Is.Empty);
        }

        [Test]
        public async Task RelayMessage_RetryResend_FlagsOnlyAGroup()
        {
            using var rig = await Rig.ConnectedAsync();
            var device = "150641817182376:2@lid";
            await rig.Socket.Inject(device, Party.Create());

            await rig.Socket.RelayMessage(Group, new Message { Conversation = "x" }, new MessageRelayOptions { MessageID = "R1", GroupStatus = true, Participant = new MessageParticipant { Jid = device, Count = 1 } });
            Assert.That(Metas(rig.Stanza("R1")).Select(Attrs), Is.EqualTo(new[] { "is_group_status=true" }));

            // the stanza of a 1:1 chat is never a group status
            await rig.Socket.RelayMessage(PeerLid, new Message { Conversation = "x" }, new MessageRelayOptions { MessageID = "R2", GroupStatus = true, Participant = new MessageParticipant { Jid = device, Count = 1 } });
            Assert.That(Metas(rig.Stanza("R2")), Is.Empty);
        }

        // ------------------------------------------------------------------ retry manager memory

        [Test]
        public void RetryManager_RemembersGroupStatusIds_AfterTheRecentEntryIsGone()
        {
            var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
            using var manager = new MessageRetryManager(Quiet, 5, time);
            var message = new Message { Conversation = "x" };

            manager.AddRecentMessage(Group, "STATUS", message, groupStatus: true);
            manager.AddRecentMessage(Group, "PLAIN", message);
            Assert.That(manager.GetRecentMessage(Group, "STATUS")!.GroupStatus, Is.True);
            Assert.That(manager.GetRecentMessage(Group, "PLAIN")!.GroupStatus, Is.False);
            Assert.That(manager.IsGroupStatusMessage(Group, "STATUS"), Is.True);
            Assert.That(manager.IsGroupStatusMessage(Group, "PLAIN"), Is.False);
            Assert.That(manager.IsGroupStatusMessage("other@g.us", "STATUS"), Is.False, "by chat and id");

            // the recent messages last 5 minutes, the group status ids 15
            time.Advance(TimeSpan.FromMinutes(6));
            Assert.That(manager.GetRecentMessage(Group, "STATUS"), Is.Null);
            Assert.That(manager.IsGroupStatusMessage(Group, "STATUS"), Is.True);
            time.Advance(TimeSpan.FromMinutes(10));
            Assert.That(manager.IsGroupStatusMessage(Group, "STATUS"), Is.False);
        }

        [Test]
        public void RetryManager_GroupStatusIds_AreBoundedTo1024()
        {
            using var manager = new MessageRetryManager(Quiet, 5, null, recentMessagesSize: 4000);
            var message = new Message { Conversation = "x" };
            for (var i = 0; i < 1030; i++) manager.AddRecentMessage(Group, "S" + i, message, groupStatus: true);

            Assert.That(MessageRetryManager.GroupStatusIdsSize, Is.EqualTo(1024));
            Assert.That(manager.IsGroupStatusMessage(Group, "S0"), Is.False, "the oldest are evicted");
            Assert.That(manager.IsGroupStatusMessage(Group, "S5"), Is.False);
            Assert.That(manager.IsGroupStatusMessage(Group, "S6"), Is.True);
            Assert.That(manager.IsGroupStatusMessage(Group, "S1029"), Is.True);
            Assert.That(MessageRetryManager.GroupStatusIdsTtl, Is.EqualTo(TimeSpan.FromMinutes(15)));

            manager.Clear();
            Assert.That(manager.IsGroupStatusMessage(Group, "S1029"), Is.False);
        }

        // ================================================================== 6. status mentions

        [Test]
        public async Task StatusMentions_AddTheMentionedUsersMeta_AndSendEachTargetANotice()
        {
            using var rig = await Rig.ConnectedAsync();
            await rig.WithOwnDevice();

            var sent = (await rig.Socket.SendMessage(Status, Text("hey"), Opts(o =>
            {
                o.StatusJidList = [PeerLid];
                o.StatusMentions = [PeerLid, Group, PeerLid]; // a duplicate counts once
            })))!;

            var status = rig.Stanza(sent.Key.Id);
            Assert.That(status.getattr("to"), Is.EqualTo(Status));
            var meta = Metas(status).Single();
            Assert.That(meta.attrs, Is.Empty);
            var mentioned = Children(meta).Single();
            Assert.That(mentioned.tag, Is.EqualTo("mentioned_users"));
            Assert.That(Children(mentioned).Select(c => c.tag + ":" + c.getattr("jid")), Is.EqualTo(new[] { "to:" + PeerLid, "to:" + Group }));

            // the user notice: a 1:1 message with the user mention meta
            var userNotice = rig.StanzaTo(PeerLid, n => Metas(n).Any(m => m.getattr("is_status_mention") == "true"));
            Assert.That(Metas(userNotice).Select(Attrs), Is.EqualTo(new[] { "is_status_mention=true" }));
            Assert.That(userNotice.getattr("type"), Is.EqualTo("text"));
            Assert.That(userNotice.getattr("id"), Is.Not.EqualTo(sent.Key.Id));

            // the group notice: a group message with the group mention meta
            var groupNotice = rig.StanzaTo(Group, n => Metas(n).Any(m => m.getattr("is_group_status_mention") == "true"));
            Assert.That(Metas(groupNotice).Select(Attrs), Is.EqualTo(new[] { "is_group_status_mention=true" }));
            Assert.That(Child(groupNotice, "enc")!.getattr("type"), Is.EqualTo("skmsg"));
        }

        [Test]
        public async Task StatusMentions_AFailedNotice_IsLoggedAndTheStatusStays()
        {
            using var rig = await Rig.ConnectedAsync();
            // this group has no metadata: its notice fails, the one for the user does not matter here
            var sent = (await rig.Socket.SendMessage(Status, Text(), Opts(o =>
            {
                o.StatusJidList = [PeerLid];
                o.StatusMentions = ["120363999999999999@g.us"];
            })))!;

            Assert.That(sent, Is.Not.Null);
            rig.Stanza(sent.Key.Id);
            Assert.That(rig.Log.Warnings, Does.Contain("failed to send status mention"));
        }

        [Test]
        public async Task StatusWithoutMentions_HasNoMeta()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Status, Text(), Opts(o => o.StatusJidList = [PeerLid])))!;
            Assert.That(Metas(rig.Stanza(sent.Key.Id)), Is.Empty);
        }

        // ================================================================== 7. association stanzas

        [Test]
        public async Task ImagePoll_SendsThePollThenTheOptionImagesAssociatedToIt()
        {
            using var rig = await Rig.ConnectedAsync();
            var hashes = new List<byte[]> { SHA(1), SHA(2) };
            var poll = (await rig.Socket.SendMessage(Group, new PollMessageContent { Name = "Pick", Values = ["Red", "Green"], SelectableCount = 1, ContentType = PollMessageContentType.Image, OptionImageHashes = hashes }))!;

            Assert.That(poll.Message.PollCreationMessageV3.PollContentType, Is.EqualTo(Message.Types.PollContentType.Image));
            Assert.That(poll.Message.PollCreationMessageV3.Options.Select(o => o.OptionHash), Is.EqualTo(new[] { PollMessageUtil.ComputeOptionHash("Red", hashes[0]), PollMessageUtil.ComputeOptionHash("Green", hashes[1]) }));
            var pollStanza = rig.Stanza(poll.Key.Id);
            Assert.That(pollStanza.getattr("type"), Is.EqualTo("poll"));
            Assert.That(Metas(pollStanza).Select(Attrs), Is.EqualTo(new[] { "polltype=creation" }));

            // the poll's ack arrives, then the option image goes out with a MEDIA_POLL association
            rig.Ack(Group, poll.Key.Id);
            Assert.That(SpinWait.SpinUntil(() => !rig.Socket.IsPending(Group, poll.Key.Id), Wait), Is.True);

            var child = (await rig.Socket.SendMessage(Group, Image(i => { i.Caption = "Red"; i.Association = new MessageAssociationOptions("MEDIA_POLL", poll); })))!;
            var wrapped = child.Message.PollCreationOptionImageMessage.Message;
            Assert.That(wrapped.ImageMessage.Caption, Is.EqualTo("Red"));
            Assert.That(wrapped.MessageContextInfo, Is.Null, "the context moves to the wrapper");
            Assert.That(child.Message.MessageContextInfo.MessageAssociation.AssociationType, Is.EqualTo(AssociationType.MediaPoll));
            Assert.That(child.Message.MessageContextInfo.MessageAssociation.ParentMessageKey.Id, Is.EqualTo(poll.Key.Id));
            Assert.That(child.Message.MessageContextInfo.MessageSecret.Length, Is.EqualTo(32), "the reporting secret was generated for the image and moves along");

            var childStanza = rig.Stanza(child.Key.Id);
            Assert.That(childStanza.getattr("type"), Is.EqualTo("media"), "the type is the child's");
            Assert.That(EncAttr(childStanza, "mediatype"), Is.EqualTo("image"));
            Assert.That(Metas(childStanza), Is.Empty, "WA only publishes the association attribute for channels");
        }

        private static byte[] SHA(byte seed) => System.Security.Cryptography.SHA256.HashData([seed]);

        [Test]
        public async Task HdImage_IsWrappedAsAnAssociatedChild_AndHasTheHdMeta()
        {
            using var rig = await Rig.ConnectedAsync();
            var sd = (await rig.Socket.SendMessage(Group, Image()))!;
            rig.Stanza(sd.Key.Id);
            rig.Ack(Group, sd.Key.Id);

            var hd = (await rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("HD", sd.Key))))!;
            Assert.That(hd.Message.AssociatedChildMessage.Message.ImageMessage, Is.Not.Null);
            var association = hd.Message.MessageContextInfo.MessageAssociation;
            Assert.That((association.AssociationType, association.ParentMessageKey.Id), Is.EqualTo((AssociationType.HdImageDualUpload, sd.Key.Id)));

            var stanza = rig.Stanza(hd.Key.Id);
            Assert.That(Metas(stanza).Select(Attrs), Is.EqualTo(new[] { "message_association_type=hd_image_dual_upload" }));
            Assert.That(stanza.getattr("type"), Is.EqualTo("media"));
            Assert.That(EncAttr(stanza, "mediatype"), Is.EqualTo("image"));
        }

        [Test]
        public async Task HdImage_AsAGroupStatus_MergesBothFlagsIntoTheFirstMeta()
        {
            // the HD restrictions do not forbid a group status, and the group status meta joins the existing meta node
            using var rig = await Rig.ConnectedAsync();
            var hd = (await rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("HD", Key("SD1", Group, true))), Opts(o => o.GroupStatus = true)))!;
            var stanza = rig.Stanza(hd.Key.Id);
            Assert.That(Metas(stanza).Select(Attrs), Is.EqualTo(new[] { "is_group_status=true,message_association_type=hd_image_dual_upload" }));
        }

        [Test]
        public async Task Album_ChildrenCarryTheAssociation_WhetherGivenAsAKeyOrAnAssociation()
        {
            using var rig = await Rig.ConnectedAsync();
            var album = Key("ALBUM1", Group, true);

            // the legacy key is written on the outer message by the content generation
            var viaKey = (await rig.Socket.SendMessage(Group, Image(i => i.AlbumParentKey = album)))!;
            Assert.That(viaKey.Message.ImageMessage, Is.Not.Null);
            Assert.That(viaKey.Message.MessageContextInfo.MessageAssociation.AssociationType, Is.EqualTo(AssociationType.MediaAlbum));
            Assert.That(viaKey.Message.MessageContextInfo.MessageAssociation.ParentMessageKey.Id, Is.EqualTo("ALBUM1"));

            var viaAssociation = (await rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("MEDIA_ALBUM", album))))!;
            Assert.That(viaAssociation.Message.ImageMessage, Is.Not.Null, "an album child is not wrapped");
            Assert.That(viaAssociation.Message.MessageContextInfo.MessageAssociation.AssociationType, Is.EqualTo(AssociationType.MediaAlbum));
            Assert.That(viaAssociation.Message.MessageContextInfo.MessageAssociation.ParentMessageKey, Is.EqualTo(album));

            Assert.That(Metas(rig.Stanza(viaKey.Key.Id)), Is.Empty);
            Assert.That(Metas(rig.Stanza(viaAssociation.Key.Id)), Is.Empty);
        }

        // ------------------------------------------------------------------ the child waits for its parent's ack

        [Test]
        public async Task Child_WaitsForThePendingAckOfItsParent()
        {
            using var rig = await Rig.ConnectedAsync();
            var parent = (await rig.Socket.SendMessage(Group, Poll()))!;
            rig.Stanza(parent.Key.Id);
            Assert.That(rig.Socket.IsPending(Group, parent.Key.Id), Is.True, "a send registers its ack");

            var child = rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("MEDIA_POLL", parent)));
            await Task.Delay(300);
            Assert.That(child.IsCompleted, Is.False, "the child is held back");
            Assert.That(rig.Socket.Uploads, Is.Zero, "nothing is uploaded before the parent was acknowledged");

            rig.Ack(Group, parent.Key.Id);
            var sent = await child.WaitAsync(Wait);
            rig.Stanza(sent!.Key.Id);
            Assert.That(SpinWait.SpinUntil(() => !rig.Socket.IsPending(Group, parent.Key.Id), Wait), Is.True);
        }

        [Test]
        public async Task Child_FailsWhenTheParentWasRejected()
        {
            using var rig = await Rig.ConnectedAsync();
            var parent = (await rig.Socket.SendMessage(Group, Poll()))!;
            rig.Stanza(parent.Key.Id);

            var child = rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("MEDIA_POLL", parent.Key)));
            rig.Ack(Group, parent.Key.Id, error: "479");
            var ex = Assert.ThrowsAsync<Boom>(async () => await child.WaitAsync(Wait))!;
            Assert.That(ex.Message, Is.EqualTo("Server rejected the message"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(479));
            Assert.That(rig.Server.Count(n => n.tag == "message" && n.getattr("id") == null), Is.Zero);
        }

        [Test]
        public async Task Child_OfAParentThatIsNotPending_IsSentAtOnce()
        {
            using var rig = await Rig.ConnectedAsync();
            var child = await rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("MEDIA_POLL", Key("UNKNOWN-PARENT", Group, true)))).WaitAsync(Wait);
            Assert.That(rig.Stanza(child!.Key.Id), Is.Not.Null);
        }

        [Test]
        public async Task Child_OfAMessageThatIsNotOurs_DoesNotWait_AndAnAlbumChildNeverWaits()
        {
            using var rig = await Rig.ConnectedAsync();
            var parent = (await rig.Socket.SendMessage(Group, Poll()))!;
            rig.Stanza(parent.Key.Id);

            var foreign = new MessageKey { Id = parent.Key.Id, RemoteJid = Group, FromMe = false };
            await rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("MEDIA_POLL", foreign))).WaitAsync(Wait);
            await rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("MEDIA_ALBUM", parent.Key))).WaitAsync(Wait);
            await rig.Socket.SendMessage(Group, Image(i => i.AlbumParentKey = parent.Key)).WaitAsync(Wait);
            Assert.That(rig.Socket.IsPending(Group, parent.Key.Id), Is.True, "the parent is still waiting for its ack");
        }

        [Test]
        public async Task Child_TimesOutWhenTheParentIsNeverAcknowledged()
        {
            using var rig = new Rig(fakeTime: true);
            await rig.ConnectAsync();
            await rig.Cache("150641817182376", "lid", 0);
            await rig.Socket.Inject("150641817182376@lid", Party.Create());
            var parent = (await rig.Socket.SendMessage(Group, Poll()))!;
            rig.Stanza(parent.Key.Id);

            var child = rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("MEDIA_POLL", parent)));
            await Task.Delay(200);
            rig.Time.Advance(TimeSpan.FromMilliseconds(5001));
            var ex = Assert.ThrowsAsync<Boom>(async () => await child.WaitAsync(Wait))!;
            Assert.That(ex.Data.StatusCode, Is.EqualTo(408));
            Assert.That(ex.Message, Is.EqualTo("Timed out waiting for a message acknowledgement"));
        }

        [Test]
        public async Task ParentAck_RetentionDoesNotEndTheEntryWhileAChildWaits()
        {
            using var rig = new Rig(fakeTime: true);
            await rig.ConnectAsync();
            await rig.Cache("150641817182376", "lid", 0);
            await rig.Socket.Inject("150641817182376@lid", Party.Create());
            var parent = (await rig.Socket.SendMessage(Group, Poll()))!;
            rig.Stanza(parent.Key.Id);

            // the retention is twice the query timeout (10 s); the child starts at 7 s, so it waits until 12 s
            rig.Time.Advance(TimeSpan.FromSeconds(7));
            var child = rig.Socket.SendMessage(Group, Image(i => i.Association = new MessageAssociationOptions("MEDIA_POLL", parent)));
            await Task.Delay(300);
            rig.Time.Advance(TimeSpan.FromSeconds(4)); // 11 s: past the retention
            await Task.Delay(300);
            Assert.That(child.IsCompleted, Is.False, "the child still waits");
            Assert.That(rig.Socket.IsPending(Group, parent.Key.Id), Is.True, "the entry stays while someone waits");

            rig.Ack(Group, parent.Key.Id);
            var sent = await child.WaitAsync(Wait);
            Assert.That(sent, Is.Not.Null);
        }

        [Test]
        public async Task ParentAck_WithoutAChild_EndsWithItsRetention()
        {
            using var rig = new Rig(fakeTime: true);
            await rig.ConnectAsync();
            await rig.Cache("150641817182376", "lid", 0);
            await rig.Socket.Inject("150641817182376@lid", Party.Create());
            var parent = (await rig.Socket.SendMessage(Group, Text()))!;
            rig.Stanza(parent.Key.Id);
            Assert.That(rig.Socket.PendingCount, Is.EqualTo(1));

            rig.Time.Advance(TimeSpan.FromSeconds(11));
            Assert.That(SpinWait.SpinUntil(() => rig.Socket.PendingCount == 0, Wait), Is.True);
        }

        [Test]
        public async Task Sends_RegisterTheirAck_ButEditsAndRetriesDoNot()
        {
            using var rig = await Rig.ConnectedAsync();
            var sent = (await rig.Socket.SendMessage(Group, Text()))!;
            Assert.That(rig.Socket.IsPending(Group, sent.Key.Id), Is.True);
            rig.Ack(Group, sent.Key.Id);
            Assert.That(SpinWait.SpinUntil(() => rig.Socket.PendingCount == 0, Wait), Is.True, "the ack completes the entry");

            await rig.Socket.RelayMessage(Group, new Message { Conversation = "x" }, new MessageRelayOptions { MessageID = "EDIT1", AdditionalAttributes = new Dictionary<string, string> { ["edit"] = "1" } });
            Assert.That(rig.Socket.IsPending(Group, "EDIT1"), Is.False);
            await rig.Socket.Inject("150641817182376:2@lid", Party.Create());
            await rig.Socket.RelayMessage(Group, new Message { Conversation = "x" }, new MessageRelayOptions { MessageID = "RETRY1", Participant = new MessageParticipant { Jid = "150641817182376:2@lid", Count = 1 } });
            Assert.That(rig.Socket.IsPending(Group, "RETRY1"), Is.False);
        }

        // ================================================================== 8. channel association

        [Test]
        public async Task Channel_MediaPollChild_HasTheAssociationMeta_AndWrapsItsImage()
        {
            using var rig = await Rig.ConnectedAsync();
            const string channel = "120363285541953068@newsletter";
            var parent = await rig.Socket.SendNewsletterMessage(channel, new NewsletterPollMessage { Name = "q", Values = ["a", "b"], SelectableCount = 1, ContentType = NewsletterPollContentType.Image, OptionImageHashes = [SHA(1), SHA(2)] });
            var pollStanza = rig.Stanza(parent!.Key.Id);
            Assert.That(Attrs(Metas(pollStanza).Single()), Is.EqualTo("contenttype=image,polltype=creation"));

            rig.Ack(channel, parent.Key.Id);
            Assert.That(SpinWait.SpinUntil(() => !rig.Socket.IsPending(channel, parent.Key.Id), Wait), Is.True);

            var child = await rig.Socket.SendNewsletterMessage(channel, new NewsletterMediaMessage
            {
                Kind = NewsletterMediaKind.Image,
                Media = new MemoryStream(Png()),
                Caption = "a",
                Association = new MessageAssociationOptions("MEDIA_POLL", parent),
            });
            var stanza = rig.Stanza(child!.Key.Id);
            Assert.That(Attrs(Metas(stanza).Single()), Is.EqualTo("message_association_type=media_poll"));
            Assert.That(stanza.getattr("type"), Is.EqualTo("media"));
            Assert.That(stanza.getattr("media_id"), Is.EqualTo("HANDLE-1"), "the upload handle survives the wrapper");
            var plaintext = Message.Parser.ParseFrom((byte[])Child(stanza, "plaintext")!.content);
            Assert.That(plaintext.PollCreationOptionImageMessage.Message.ImageMessage.Caption, Is.EqualTo("a"));
            Assert.That(plaintext.MessageContextInfo.MessageAssociation.ParentMessageKey.Id, Is.EqualTo(parent.Key.Id));
            Assert.That(Child(stanza, "plaintext")!.getattr("mediatype"), Is.EqualTo("image"));
        }

        [TestCase("HD", "hd_image_dual_upload")]
        [TestCase("HD_IMAGE_DUAL_UPLOAD", "hd_image_dual_upload")]
        [TestCase("MEDIA_ALBUM", null)]
        [TestCase("ORIGINAL_IMAGE_DUAL_UPLOAD", null)]
        public async Task Channel_ImageAssociation_MetaAttribute(string type, string? expected)
        {
            using var rig = await Rig.ConnectedAsync();
            const string channel = "120363285541953068@newsletter";
            var sent = await rig.Socket.SendNewsletterMessage(channel, new NewsletterMediaMessage
            {
                Kind = NewsletterMediaKind.Image,
                Media = new MemoryStream(Png()),
                Association = new MessageAssociationOptions(type, Key("PARENT", channel, true)),
            });
            var stanza = rig.Stanza(sent!.Key.Id);
            Assert.That(Metas(stanza).Select(Attrs), Is.EqualTo(expected == null ? Array.Empty<string>() : new[] { "message_association_type=" + expected }));
            var plaintext = Message.Parser.ParseFrom((byte[])Child(stanza, "plaintext")!.content);
            Assert.That(plaintext.ImageMessage, Is.Not.Null, "a channel HD image is not wrapped");
            Assert.That(plaintext.MessageContextInfo.MessageAssociation.AssociationType, Is.EqualTo(MessageAssociationTypes.All[type == "HD" ? "HD_IMAGE_DUAL_UPLOAD" : type]));
        }

        [Test]
        public async Task Channel_AssociationErrors()
        {
            using var rig = await Rig.ConnectedAsync();
            const string channel = "120363285541953068@newsletter";
            var video = new NewsletterMediaMessage { Kind = NewsletterMediaKind.Video, Media = new MemoryStream([1]), Association = new MessageAssociationOptions("MEDIA_POLL", Key("P", channel)) };
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.SendNewsletterMessage(channel, video))!.Message, Is.EqualTo("Association type MEDIA_POLL requires image content"));

            var gif = new NewsletterMediaMessage { Kind = NewsletterMediaKind.Gif, Media = new MemoryStream([1]), Association = new MessageAssociationOptions("HD", Key("P", channel)) };
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.SendNewsletterMessage(channel, gif))!.Message, Is.EqualTo("Association type HD requires a regular video"));

            var both = new NewsletterMediaMessage { Kind = NewsletterMediaKind.Image, Media = new MemoryStream([1]), AlbumParentKey = Key("P", channel), Association = new MessageAssociationOptions("MEDIA_ALBUM", Key("P", channel)) };
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.SendNewsletterMessage(channel, both))!.Message, Is.EqualTo("Use either association or albumParentKey"));
            Assert.That(rig.Socket.Uploads, Is.Zero);

            var noHashes = new NewsletterPollMessage { Name = "q", Values = ["a", "b"], ContentType = NewsletterPollContentType.Image };
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.SendNewsletterMessage(channel, noHashes))!.Message, Is.EqualTo("Provide one SHA-256 image digest per image poll option"));
        }

        // ================================================================== 9. the type attribute

        private static IEnumerable<TestCaseData> TypeCases()
        {
            static Message Msg(Action<Message> set) { var m = new Message(); set(m); return m; }
            yield return new TestCaseData(Msg(m => m.Conversation = "hi"), "text").SetName("Type_Conversation");
            yield return new TestCaseData(Msg(m => m.ExtendedTextMessage = new Message.Types.ExtendedTextMessage { Text = "hi" }), "text").SetName("Type_ExtendedText");
            yield return new TestCaseData(Msg(m => m.ReactionMessage = new Message.Types.ReactionMessage { Text = "x" }), "reaction").SetName("Type_Reaction");
            yield return new TestCaseData(Msg(m => m.EncReactionMessage = new Message.Types.EncReactionMessage()), "reaction").SetName("Type_EncReaction");
            yield return new TestCaseData(Msg(m => m.PollCreationMessageV3 = new Message.Types.PollCreationMessage { Name = "q" }), "poll").SetName("Type_PollCreationV3");
            yield return new TestCaseData(Msg(m => m.PollCreationMessage = new Message.Types.PollCreationMessage { Name = "q" }), "poll").SetName("Type_PollCreation");
            yield return new TestCaseData(Msg(m => m.PollUpdateMessage = new Message.Types.PollUpdateMessage()), "poll").SetName("Type_PollUpdate");
            yield return new TestCaseData(Msg(m => m.EventMessage = new Message.Types.EventMessage { Name = "e" }), "event").SetName("Type_Event");
            yield return new TestCaseData(Msg(m => m.ImageMessage = new Message.Types.ImageMessage()), "media").SetName("Type_Image");
            yield return new TestCaseData(Msg(m => m.VideoMessage = new Message.Types.VideoMessage()), "media").SetName("Type_Video");
            yield return new TestCaseData(Msg(m => m.AudioMessage = new Message.Types.AudioMessage { Ptt = true }), "media").SetName("Type_VoiceNote");
            yield return new TestCaseData(Msg(m => m.DocumentMessage = new Message.Types.DocumentMessage()), "media").SetName("Type_Document");
            yield return new TestCaseData(Msg(m => m.StickerMessage = new Message.Types.StickerMessage()), "media").SetName("Type_Sticker");
            yield return new TestCaseData(Msg(m => m.ContactMessage = new Message.Types.ContactMessage { DisplayName = "c" }), "media").SetName("Type_Contact");
            yield return new TestCaseData(Msg(m => m.ContactsArrayMessage = new Message.Types.ContactsArrayMessage()), "media").SetName("Type_ContactsArray");
            yield return new TestCaseData(Msg(m => m.LiveLocationMessage = new Message.Types.LiveLocationMessage()), "media").SetName("Type_LiveLocation");
            yield return new TestCaseData(Msg(m => m.GroupInviteMessage = new Message.Types.GroupInviteMessage()), "media").SetName("Type_GroupInvite");
            yield return new TestCaseData(Msg(m => m.LocationMessage = new Message.Types.LocationMessage()), "text").SetName("Type_Location");
            yield return new TestCaseData(Msg(m => m.ProtocolMessage = new Message.Types.ProtocolMessage { Type = Message.Types.ProtocolMessage.Types.Type.Revoke }), "text").SetName("Type_Revoke");
            yield return new TestCaseData(Msg(m => m.ViewOnceMessage = new Message.Types.FutureProofMessage { Message = new Message { ImageMessage = new Message.Types.ImageMessage() } }), "media").SetName("Type_ViewOnceImage");
            yield return new TestCaseData(Msg(m => m.EphemeralMessage = new Message.Types.FutureProofMessage { Message = new Message { ReactionMessage = new Message.Types.ReactionMessage() } }), "reaction").SetName("Type_EphemeralReaction");
            yield return new TestCaseData(Msg(m => m.AssociatedChildMessage = new Message.Types.FutureProofMessage { Message = new Message { ImageMessage = new Message.Types.ImageMessage() } }), "media").SetName("Type_HdChild");
            yield return new TestCaseData(Msg(m => m.PollCreationOptionImageMessage = new Message.Types.FutureProofMessage { Message = new Message { ImageMessage = new Message.Types.ImageMessage() } }), "media").SetName("Type_PollOptionImage");
            yield return new TestCaseData(Msg(m => m.GroupStatusMessageV2 = new Message.Types.FutureProofMessage { Message = new Message { PollCreationMessageV3 = new Message.Types.PollCreationMessage() } }), "poll").SetName("Type_GroupStatusPoll");
        }

        [TestCaseSource(nameof(TypeCases))]
        public async Task RelayedStanza_HasTheMessageType_InAGroup(Message message, string expected)
        {
            using var rig = await Rig.ConnectedAsync();
            await rig.Socket.RelayMessage(Group, message, new MessageRelayOptions { MessageID = "T1" });
            Assert.That(rig.Stanza("T1").getattr("type"), Is.EqualTo(expected));
        }

        [Test]
        public async Task RelayedStanza_HasTheMessageType_In1On1AndForStatus_AndAnAttributeCanStillOverrideIt()
        {
            using var rig = await Rig.ConnectedAsync();
            await rig.WithOwnDevice();
            await rig.Socket.RelayMessage(PeerLid, new Message { ReactionMessage = new Message.Types.ReactionMessage { Text = "x" } }, new MessageRelayOptions { MessageID = "T2" });
            Assert.That(rig.Stanza("T2").getattr("type"), Is.EqualTo("reaction"));

            await rig.Socket.RelayMessage(PeerLid, new Message { ImageMessage = new Message.Types.ImageMessage() }, new MessageRelayOptions { MessageID = "T3" });
            Assert.That(rig.Stanza("T3").getattr("type"), Is.EqualTo("media"));

            await rig.Socket.RelayMessage(Status, new Message { ImageMessage = new Message.Types.ImageMessage() }, new MessageRelayOptions { MessageID = "T4", StatusJidList = [PeerLid] });
            Assert.That(rig.Stanza("T4").getattr("type"), Is.EqualTo("media"));

            await rig.Socket.RelayMessage(Group, new Message { Conversation = "x" }, new MessageRelayOptions { MessageID = "T5", AdditionalAttributes = new Dictionary<string, string> { ["type"] = "custom" } });
            Assert.That(rig.Stanza("T5").getattr("type"), Is.EqualTo("custom"));
        }

        [Test]
        public async Task SendMessage_Kinds_HaveTheUpstreamType()
        {
            using var rig = await Rig.ConnectedAsync();
            async Task<string> TypeOf(IAnyMessageContent content)
            {
                var sent = (await rig.Socket.SendMessage(Group, content))!;
                return rig.Stanza(sent.Key.Id).getattr("type")!;
            }

            Assert.That(await TypeOf(Text()), Is.EqualTo("text"));
            Assert.That(await TypeOf(Poll()), Is.EqualTo("poll"));
            Assert.That(await TypeOf(Image()), Is.EqualTo("media"));
            Assert.That(await TypeOf(new ReactMessageContent { Key = Key("X", Group, false), ReactText = "x" }), Is.EqualTo("reaction"));
            Assert.That(await TypeOf(new LocationMessageContent { Location = new Message.Types.LocationMessage { DegreesLatitude = 1, DegreesLongitude = 2 } }), Is.EqualTo("text"));
        }

        [Test]
        public async Task ChannelStanza_UsesTheSameType()
        {
            using var rig = await Rig.ConnectedAsync();
            const string channel = "120363285541953068@newsletter";
            var text = await rig.Socket.SendNewsletterMessage(channel, new NewsletterTextMessage { Text = "x" });
            Assert.That(rig.Stanza(text!.Key.Id).getattr("type"), Is.EqualTo("text"));
            var media = await rig.Socket.SendNewsletterMessage(channel, new NewsletterMediaMessage { Kind = NewsletterMediaKind.Image, Media = new MemoryStream(Png()) });
            Assert.That(rig.Stanza(media!.Key.Id).getattr("type"), Is.EqualTo("media"));
        }
    }
}
