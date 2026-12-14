using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Media;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.WAUSync.Protocols;
using BaileysCSharp.Tests.TestUtils;
using Proto;
using System.Text;
using System.Text.Json;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Tests of the Baileys 7.2.1 changes that are pure functions: video metadata, animated WebP, wrapped media types, quoted context, MEX catalog, group results.</summary>
    public class M9UtilTests
    {
        private static byte[] C(params byte[][] parts) => TestAudio.Concat(parts);

        // ------------------------------------------------------------------ getVideoMetadata

        private static byte[] Video(params byte[][] moovChildren) => C(TestMp4.Ftyp(), TestMp4.Box("mdat", new byte[2048]), TestMp4.Box("moov", moovChildren));

        private static byte[] StandardVideo() => Video(TestMp4.Mvhd(1000, 34_750), TestMp4.Trak(TestMp4.Tkhd(1920, 1080), "vide"));

        private static async Task<VideoMetadata?> MetadataOf(byte[] data)
        {
            var path = Path.Combine(Path.GetTempPath(), $"test-video-metadata-{Guid.NewGuid():N}.mp4");
            await File.WriteAllBytesAsync(path, data);
            try
            {
                var fromFile = await MediaMessageUtil.GetVideoMetadata(path);
                Assert.That(await MediaMessageUtil.GetVideoMetadata(data), Is.EqualTo(fromFile), "buffer and file agree");
                return fromFile;
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public async Task VideoMetadata_MoovAfterMediaData_ReadsDurationAndSize()
        {
            var meta = await MetadataOf(C(TestMp4.Ftyp(), TestMp4.Box("mdat", new byte[4096]),
                TestMp4.Box("moov", TestMp4.Mvhd(1000, 34_750), TestMp4.Trak(TestMp4.Tkhd(0, 0), "soun"), TestMp4.Trak(TestMp4.Tkhd(1920, 1080), "vide"))));
            Assert.That(meta, Is.EqualTo(new VideoMetadata(35, 1920, 1080)));
        }

        [Test]
        public async Task VideoMetadata_Version1Boxes()
        {
            var meta = await MetadataOf(C(TestMp4.Ftyp(), TestMp4.Box("moov", TestMp4.Mvhd(90_000, 90_000L * 600, 1), TestMp4.Trak(TestMp4.Tkhd(3840, 2160, 1), "vide"))));
            Assert.That(meta, Is.EqualTo(new VideoMetadata(600, 3840, 2160)));
        }

        [Test]
        public async Task VideoMetadata_RotatedVideo_SwapsWidthAndHeight()
        {
            var meta = await MetadataOf(C(TestMp4.Ftyp(), TestMp4.Box("moov", TestMp4.Mvhd(600, 6000), TestMp4.Trak(TestMp4.Tkhd(1920, 1080, 0, TestMp4.Rotate90Matrix), "vide"))));
            Assert.That(meta, Is.EqualTo(new VideoMetadata(10, 1080, 1920)));
        }

        [Test]
        public async Task VideoMetadata_StepsOverALargeSizeBox()
        {
            var meta = await MetadataOf(C(TestMp4.Ftyp(), TestMp4.LargeBox("mdat", new byte[1024]),
                TestMp4.Box("moov", TestMp4.Mvhd(1000, 2500), TestMp4.Trak(TestMp4.Tkhd(640, 480), "vide"))));
            Assert.That(meta, Is.EqualTo(new VideoMetadata(3, 640, 480)));
        }

        [TestCase(10_200u, 11u)]
        [TestCase(300u, 1u)]
        public async Task VideoMetadata_RoundsAPartialSecondUp(uint duration, uint expected)
        {
            var meta = await MetadataOf(C(TestMp4.Ftyp(), TestMp4.Box("moov", TestMp4.Mvhd(1000, duration), TestMp4.Trak(TestMp4.Tkhd(320, 240), "vide"))));
            Assert.That(meta, Is.EqualTo(new VideoMetadata(expected, 320, 240)));
        }

        [Test]
        public async Task VideoMetadata_NoRecordedDuration_LeavesItOut()
        {
            var meta = await MetadataOf(C(TestMp4.Ftyp(), TestMp4.Box("moov", TestMp4.Mvhd(1000, 0), TestMp4.Trak(TestMp4.Tkhd(1280, 720), "vide"))));
            Assert.That(meta, Is.EqualTo(new VideoMetadata(null, 1280, 720)));
        }

        [Test]
        public async Task VideoMetadata_DurationOverflowingUint32_LeavesItOut()
        {
            var meta = await MetadataOf(C(TestMp4.Ftyp(), TestMp4.Box("moov", TestMp4.Mvhd(1, 1L << 40, 1), TestMp4.Trak(TestMp4.Tkhd(1280, 720), "vide"))));
            Assert.That(meta, Is.EqualTo(new VideoMetadata(null, 1280, 720)));
        }

        [Test]
        public async Task VideoMetadata_UnknownBoxVersion_IsSkipped()
        {
            var meta = await MetadataOf(C(TestMp4.Ftyp(), TestMp4.Box("moov", TestMp4.Mvhd(1000, 5000, 2),
                TestMp4.Trak(TestMp4.Tkhd(1920, 1080, 2), "vide"), TestMp4.Trak(TestMp4.Tkhd(640, 480), "vide"))));
            Assert.That(meta, Is.EqualTo(new VideoMetadata(null, 640, 480)));
        }

        [Test]
        public async Task VideoMetadata_NotAnMp4_IsNull()
            => Assert.That(await MetadataOf(TestAudio.Latin1("this is not a video")), Is.Null);

        [Test]
        public async Task VideoMetadata_TruncatedMoov_IsNull()
        {
            var complete = C(TestMp4.Ftyp(), TestMp4.Box("moov", TestMp4.Mvhd(1000, 5000), TestMp4.Trak(TestMp4.Tkhd(640, 480), "vide")));
            Assert.That(await MetadataOf(complete.Take(complete.Length - 40).ToArray()), Is.Null);
        }

        // ------------------------------------------------------------------ video content

        private static VideoMessageContent VideoContent(byte[] data, uint seconds = 0, uint width = 0, uint height = 0)
            => new() { Video = new MemoryStream(data), Seconds = seconds, Width = width, Height = height };

        [Test]
        public async Task VideoContent_FillsDurationAndSizeFromTheFile()
        {
            var content = VideoContent(StandardVideo());
            await content.Process();
            Assert.That((content.Seconds, content.Width, content.Height), Is.EqualTo((35u, 1920u, 1080u)));
        }

        [Test]
        public async Task VideoContent_KeepsWhatTheCallerSet()
        {
            var content = VideoContent(StandardVideo(), 7, 480, 848);
            await content.Process();
            Assert.That((content.Seconds, content.Width, content.Height), Is.EqualTo((7u, 480u, 848u)));
        }

        [Test]
        public async Task VideoContent_CallerSize_OnlyDurationIsFilled()
        {
            var content = VideoContent(StandardVideo(), 0, 480, 848);
            await content.Process();
            Assert.That((content.Seconds, content.Width, content.Height), Is.EqualTo((35u, 480u, 848u)));
        }

        [Test]
        public async Task VideoContent_Unreadable_StaysEmptyAndDoesNotThrow()
        {
            var content = VideoContent(TestAudio.Latin1("not an mp4"));
            await content.Process();
            Assert.That((content.Seconds, content.Width, content.Height), Is.EqualTo((0u, 0u, 0u)));
        }

        // ------------------------------------------------------------------ animated webp

        private static byte[] Vp8xWebp(byte flags)
        {
            var buf = new byte[30];
            TestAudio.Latin1("RIFF").CopyTo(buf, 0);
            BitConverter.GetBytes((uint)(buf.Length - 8)).CopyTo(buf, 4);
            TestAudio.Latin1("WEBP").CopyTo(buf, 8);
            TestAudio.Latin1("VP8X").CopyTo(buf, 12);
            BitConverter.GetBytes(10u).CopyTo(buf, 16);
            buf[20] = flags;
            return buf;
        }

        private static byte[] SimpleWebp()
        {
            var buf = new byte[30];
            TestAudio.Latin1("RIFF").CopyTo(buf, 0);
            BitConverter.GetBytes((uint)(buf.Length - 8)).CopyTo(buf, 4);
            TestAudio.Latin1("WEBP").CopyTo(buf, 8);
            TestAudio.Latin1("VP8 ").CopyTo(buf, 12);
            return buf;
        }

        [Test]
        public void IsAnimatedWebp_DetectsTheAnimationFlag()
        {
            Assert.That(MediaMessageUtil.IsAnimatedWebp(Vp8xWebp(0x02)), Is.True);
            Assert.That(MediaMessageUtil.IsAnimatedWebp(Vp8xWebp(0x02 | 0x10)), Is.True);
        }

        [Test]
        public void IsAnimatedWebp_StaticFiles_AreFalse()
        {
            Assert.That(MediaMessageUtil.IsAnimatedWebp(Vp8xWebp(0x10)), Is.False);
            Assert.That(MediaMessageUtil.IsAnimatedWebp(SimpleWebp()), Is.False);
        }

        [Test]
        public void IsAnimatedWebp_NonWebpOrTruncated_IsFalse()
        {
            Assert.That(MediaMessageUtil.IsAnimatedWebp(TestAudio.Latin1("not a webp file at all")), Is.False);
            Assert.That(MediaMessageUtil.IsAnimatedWebp(Vp8xWebp(0x02).Take(20).ToArray()), Is.False);
            Assert.That(MediaMessageUtil.IsAnimatedWebp([]), Is.False);
        }

        [Test]
        public async Task IsAnimatedWebpFile_ReadsTheHeaderFromDisk()
        {
            var path = Path.Combine(Path.GetTempPath(), $"test-sticker-{Guid.NewGuid():N}.webp");
            try
            {
                await File.WriteAllBytesAsync(path, Vp8xWebp(0x02));
                Assert.That(await MediaMessageUtil.IsAnimatedWebpFile(path), Is.True);
                await File.WriteAllBytesAsync(path, Vp8xWebp(0x10));
                Assert.That(await MediaMessageUtil.IsAnimatedWebpFile(path), Is.False);
            }
            finally
            {
                File.Delete(path);
            }
        }

        // ------------------------------------------------------------------ <enc mediatype>

        private static Message Image() => new() { ImageMessage = new Message.Types.ImageMessage { Mimetype = "image/jpeg" } };
        private static Message Doc() => new() { DocumentMessage = new Message.Types.DocumentMessage { Mimetype = "application/pdf" } };
        private static Message Fp(Func<Message.Types.FutureProofMessage, Message> wrap, Message inner) => wrap(new Message.Types.FutureProofMessage { Message = inner });

        private static IEnumerable<TestCaseData> EncMediaTypeCases()
        {
            yield return new TestCaseData(Fp(f => new Message { ViewOnceMessage = f }, Image()), "image").SetName("view once image");
            yield return new TestCaseData(Fp(f => new Message { ViewOnceMessage = f }, new Message { VideoMessage = new Message.Types.VideoMessage() }), "video").SetName("view once video");
            yield return new TestCaseData(Fp(f => new Message { ViewOnceMessageV2Extension = f }, new Message { AudioMessage = new Message.Types.AudioMessage { Ptt = true } }), "ptt").SetName("view once voice note");
            yield return new TestCaseData(Fp(f => new Message { ViewOnceMessageV2 = f }, Image()), "image").SetName("viewOnceMessageV2 image");
            yield return new TestCaseData(Fp(f => new Message { EphemeralMessage = f }, Image()), "image").SetName("disappearing image");
            yield return new TestCaseData(Fp(f => new Message { EphemeralMessage = f }, Fp(g => new Message { ViewOnceMessage = g }, Image())), "image").SetName("disappearing view once image");
            yield return new TestCaseData(Fp(f => new Message { DocumentWithCaptionMessage = f }, Doc()), "document").SetName("document with caption");
            yield return new TestCaseData(Fp(f => new Message { GroupMentionedMessage = f }, Image()), "image").SetName("group mention around an image");
            yield return new TestCaseData(Fp(f => new Message { AssociatedChildMessage = f }, Image()), "image").SetName("associated child image");
            yield return new TestCaseData(new Message { PtvMessage = new Message.Types.VideoMessage() }, "ptv").SetName("round video");
            yield return new TestCaseData(new Message { LocationMessage = new Message.Types.LocationMessage { DegreesLatitude = 1, DegreesLongitude = 2 } }, "location").SetName("location");
            yield return new TestCaseData(new Message { LocationMessage = new Message.Types.LocationMessage { IsLive = true } }, "livelocation").SetName("live location shared as a location");
            yield return new TestCaseData(Image(), "image").SetName("plain image");
            yield return new TestCaseData(Doc(), "document").SetName("plain document");
            yield return new TestCaseData(new Message { Conversation = "hi" }, null).SetName("text");
            yield return new TestCaseData(Fp(f => new Message { ViewOnceMessage = f }, new Message { Conversation = "hi" }), null).SetName("view once wrapper around text");
            yield return new TestCaseData(Fp(f => new Message { EphemeralMessage = f }, new Message { Conversation = "hi" }), null).SetName("disappearing text");
        }

        [TestCaseSource(nameof(EncMediaTypeCases))]
        public void EncMediaType_UnwrapsBeforePickingTheType(Message message, string? expected)
            => Assert.That(MessageStanzaUtil.GetEncMediaType(message), Is.EqualTo(expected));

        [TestCase("PollCreationMessage")]
        [TestCase("PollCreationMessageV2")]
        [TestCase("PollCreationMessageV3")]
        [TestCase("PollCreationMessageV5")]
        [TestCase("PollCreationMessageV6")]
        public void MessageType_PollVersions_AreAPoll(string field)
        {
            var message = new Message();
            typeof(Message).GetProperty(field)!.SetValue(message, new Message.Types.PollCreationMessage { Name = "Lunch?" });
            Assert.That(MessageStanzaUtil.GetMessageType(message), Is.EqualTo("poll"));
        }

        // ------------------------------------------------------------------ pollCreationMessageV6

        [Test]
        public void PollV6_RoundTripsAndIsShareableWithGroupHistory()
        {
            var poll = new Message.Types.PollCreationMessage { Name = "Lunch?", EndTime = 1_800_000_000, HideParticipantName = true };
            poll.Options.Add(new Message.Types.PollCreationMessage.Types.Option { OptionName = "Pizza" });
            var decoded = Message.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(new Message { PollCreationMessageV6 = poll }));
            Assert.That(decoded.PollCreationMessageV6.EndTime, Is.EqualTo(1_800_000_000));
            Assert.That(GroupHistoryUtil.IsGroupHistoryShareableMessage(new WebMessageInfo { Key = new MessageKey { RemoteJid = "1@g.us", Id = "P" }, Message = decoded }), Is.True);
        }

        // ------------------------------------------------------------------ audio sticker

        [Test]
        public void AudioSticker_IsUnwrappedAsFutureProofContent()
        {
            var message = new Message { AudioStickerMessage = new Message.Types.FutureProofMessage { Message = new Message { AudioMessage = new Message.Types.AudioMessage { Ptt = true } } } };
            Assert.That(MessageUtil.NormalizeMessageContent(message)?.AudioMessage, Is.Not.Null);
        }

        // ------------------------------------------------------------------ quoted context

        private const string Me = "100000000001:3@s.whatsapp.net";

        private static ContextInfo? QuotedContext(string chat, MessageKey key)
        {
            var quoted = new WebMessageInfo { Key = key, Message = new Message { Conversation = "hi" } };
            var info = MessageUtil.GenerateWAMessageFromContent(chat, new Message { ExtendedTextMessage = new Message.Types.ExtendedTextMessage { Text = "reply" } },
                new MessageGenerationOptions(null!) { Quoted = quoted, UserJid = Me });
            return info.Message.ExtendedTextMessage.ContextInfo;
        }

        [Test]
        public void QuotedContext_SameOneToOneChat_HasNoRemoteJid()
        {
            var ctx = QuotedContext("100000000002@s.whatsapp.net", new MessageKey { RemoteJid = "100000000002:0@s.whatsapp.net", Id = "Q" });
            Assert.That(ctx!.RemoteJid, Is.Empty);
            Assert.That(ctx.Participant, Is.EqualTo("100000000002@s.whatsapp.net"));
        }

        [Test]
        public void QuotedContext_LidKeyWithPnAlternate_HasNoRemoteJid()
        {
            var ctx = QuotedContext("100000000002@s.whatsapp.net", new MessageKey { RemoteJid = "200000000002@lid", RemoteJidAlt = "100000000002@s.whatsapp.net", Id = "Q" });
            Assert.That(ctx!.RemoteJid, Is.Empty);
            Assert.That(ctx.Participant, Is.EqualTo("200000000002@lid"));
        }

        [Test]
        public void QuotedContext_PnKeyInALidChatWithAlternate_HasNoRemoteJid()
        {
            var ctx = QuotedContext("200000000002@lid", new MessageKey { RemoteJid = "100000000002@s.whatsapp.net", RemoteJidAlt = "200000000002@lid", Id = "Q" });
            Assert.That(ctx!.RemoteJid, Is.Empty);
        }

        [TestCase("120363000000000000@g.us", "100000000002@s.whatsapp.net")]
        [TestCase("status@broadcast", "100000000002@s.whatsapp.net")]
        [TestCase("100000000003@s.whatsapp.net", "100000000002@s.whatsapp.net")]
        public void QuotedContext_OtherChat_KeepsRemoteJid(string quotedChat, string replyChat)
        {
            var ctx = QuotedContext(replyChat, new MessageKey { RemoteJid = quotedChat, Participant = "100000000004@s.whatsapp.net", Id = "Q" });
            Assert.That(ctx!.RemoteJid, Is.EqualTo(quotedChat));
        }

        // ------------------------------------------------------------------ catalog over MEX

        [Test]
        public void Catalog_QueryIdsAndVariables()
        {
            Assert.That(QueryIds.CATALOG, Is.EqualTo("29516483177936279"));
            Assert.That(QueryIds.CATALOG_COLLECTIONS, Is.EqualTo("29398139243143451"));

            var variables = JsonSerializer.Serialize(BusinessSocket.BuildGetCatalogVariables("5511999999999@s.whatsapp.net", 50, "cursor-1"));
            Assert.That(variables, Is.EqualTo("{\"request\":{\"product_catalog\":{\"jid\":\"5511999999999@s.whatsapp.net\",\"allow_shop_source\":\"ALLOWSHOPSOURCE_TRUE\",\"width\":\"100\",\"height\":\"100\",\"limit\":\"50\",\"after\":\"cursor-1\"}}}"));

            var noCursor = JsonSerializer.Serialize(BusinessSocket.BuildGetCatalogVariables("1@s.whatsapp.net", null, null));
            Assert.That(noCursor, Does.Contain("\"limit\":\"10\"").And.Not.Contain("after"));

            var collections = JsonSerializer.Serialize(BusinessSocket.BuildGetCollectionsVariables("1@s.whatsapp.net", 5));
            Assert.That(collections, Is.EqualTo("{\"request\":{\"collections\":{\"biz_jid\":\"1@s.whatsapp.net\",\"collection_limit\":\"5\",\"item_limit\":\"5\",\"width\":\"100\",\"height\":\"100\"}}}"));
        }

        private static JsonElement? Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

        private const string ProductJson = "{\"id\":\"7000000000000001\",\"retailer_id\":\"SKU-01\",\"is_hidden\":false,\"name\":\"Product Title\",\"description\":\"Description\",\"url\":null,\"currency\":\"INR\",\"price\":\"10000\",\"status_info\":{\"status\":\"APPROVED\",\"can_appeal\":false},\"media\":{\"images\":[{\"id\":\"1\",\"original_image_url\":\"https://o\",\"request_image_url\":\"https://r\"}]}}";

        [Test]
        public void Catalog_ParsesTheMexResult()
        {
            var result = BusinessUtils.ParseCatalogGraphQL(Json("{\"product_catalog\":{\"products\":[" + ProductJson + "],\"paging\":{\"before\":\"\",\"after\":\"cursor-2\"}}}"));
            Assert.That(result.NextPageCursor, Is.EqualTo("cursor-2"));
            var product = result.Products.Single();
            Assert.That(product.Id, Is.EqualTo("7000000000000001"));
            Assert.That(product.RetailerId, Is.EqualTo("SKU-01"));
            Assert.That(product.Name, Is.EqualTo("Product Title"));
            Assert.That(product.Price, Is.EqualTo(10000));
            Assert.That(product.Currency, Is.EqualTo("INR"));
            Assert.That(product.Url, Is.Null);
            Assert.That(product.ImageUrls["requested"], Is.EqualTo("https://r"));
            Assert.That(product.ImageUrls["original"], Is.EqualTo("https://o"));
            Assert.That(product.ReviewStatus["whatsapp"], Is.EqualTo("APPROVED"));
        }

        [Test]
        public void Catalog_EmptyCatalog_HasNoProductsAndNoCursor()
        {
            var result = BusinessUtils.ParseCatalogGraphQL(Json("{\"product_catalog\":null}"));
            Assert.That(result.Products, Is.Empty);
            Assert.That(result.NextPageCursor, Is.Null);
        }

        [Test]
        public void Collections_ParsesTheMexResult()
        {
            var result = BusinessUtils.ParseCollectionsGraphQL(Json("{\"collections\":[{\"id\":\"c1\",\"name\":\"Shoes\",\"products\":[" + ProductJson + "],\"status_info\":{\"status\":\"APPROVED\",\"can_appeal\":false}}]}"));
            var collection = result.Collections.Single();
            Assert.That(collection.Id, Is.EqualTo("c1"));
            Assert.That(collection.Name, Is.EqualTo("Shoes"));
            Assert.That(collection.Products.Single().Id, Is.EqualTo("7000000000000001"));
        }

        // ------------------------------------------------------------------ groups

        private static BinaryNode N(string tag, Dictionary<string, string>? attrs = null, params BinaryNode[] children)
        {
            var node = new BinaryNode(tag) { attrs = attrs ?? new(), content = children.Length > 0 ? children : null };
            return node;
        }

        private static BinaryNode ActionResult(string action, Dictionary<string, string> participant)
            => N("iq", new() { ["type"] = "result" }, N(action, null, N("participant", participant)));

        [TestCase(ParticipantAction.Add)]
        [TestCase(ParticipantAction.Remove)]
        [TestCase(ParticipantAction.Promote)]
        [TestCase(ParticipantAction.Demote)]
        public void GroupParticipantsUpdate_ReturnsThePhoneNumberOfALidParticipant(ParticipantAction action)
        {
            var result = GroupSocket.ParseGroupParticipantsUpdate(ActionResult(action.ToString().ToLower(), new() { ["jid"] = "200000000002@lid", ["phone_number"] = "100000000002@s.whatsapp.net" }), action).Single();
            Assert.That((result.Status, result.Jid, result.PhoneNumber), Is.EqualTo(("200", "200000000002@lid", "100000000002@s.whatsapp.net")));
        }

        [Test]
        public void GroupParticipantsUpdate_NoPhoneNumber_LeavesItNull()
        {
            var result = GroupSocket.ParseGroupParticipantsUpdate(ActionResult("add", new() { ["jid"] = "100000000002@s.whatsapp.net", ["error"] = "403" }), ParticipantAction.Add).Single();
            Assert.That((result.Status, result.Jid), Is.EqualTo(("403", "100000000002@s.whatsapp.net")));
            Assert.That(result.PhoneNumber, Is.Null);
        }

        // ------------------------------------------------------------------ newsletter create

        private static BinaryNode MexResult(string json) => N("iq", new() { ["type"] = "result" }, new BinaryNode("result") { content = Encoding.UTF8.GetBytes(json) });

        [Test]
        public void NewsletterCreate_WithoutPictureOrDescription_Parses()
        {
            var created = NewsletterSocket.ParseNewsletterCreateResult(MexResult("{\"data\":{\"xwa2_newsletter_create\":{\"id\":\"120363000000000000@newsletter\",\"state\":{\"type\":\"ACTIVE\"},\"thread_metadata\":{\"creation_time\":\"1700000000\",\"description\":null,\"name\":{\"text\":\"Channel\"},\"picture\":null,\"preview\":null,\"invite\":\"abc\"},\"viewer_metadata\":{\"mute\":\"OFF\",\"role\":\"OWNER\"}}}}"));
            Assert.That(created.Id, Is.EqualTo("120363000000000000@newsletter"));
        }

        [Test]
        public void NewsletterCreate_NullResult_IsABoom()
        {
            Assert.Throws<Boom>(() => NewsletterSocket.ParseNewsletterCreateResult(MexResult("{\"data\":{\"xwa2_newsletter_create\":null}}")));
            Assert.Throws<Boom>(() => NewsletterSocket.ParseNewsletterCreateResult(N("iq")));
        }

        // ------------------------------------------------------------------ bot profile

        [Test]
        public void BotProfile_EmptyBotNode_IsNull()
            => Assert.That(new USyncBotProfileProtocol().Parse(N("bot")), Is.Null);

        // ------------------------------------------------------------------ communities

        [Test]
        public void Community_GroupNodeDefaultSubCommunity_IsRead()
        {
            var group = N("group", new() { ["id"] = "120363000000000001", ["subject"] = "Community", ["creation"] = "1700000000" },
                N("parent"), N("default_sub_community", new() { ["id"] = "120363000000000002" }));
            var metadata = CommunityUtils.ExtractCommunityMetadata(N("iq", new() { ["type"] = "result" }, group));
            Assert.That(metadata, Is.Not.Null);
        }
    }
}
