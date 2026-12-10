using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Proto;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AssociationType = Proto.MessageAssociation.Types.AssociationType;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M8 part F4: group history sharing. Unit level (this file): the <c>GroupHistory</c> wire format, message selection, import processing, size limits, the
    /// download, reporting tokens, the <c>group-history</c> media type, the <c>group_history_toggle</c> app state action, the member share history mode
    /// (create option, mutation, notification, metadata) and the registration payload with <c>supportGroupHistory</c>. The socket level (send, receive, retry)
    /// is in <see cref="M8PartF4SocketTests"/>.
    /// Golden data (<c>TestData/f4-golden.json</c>) was produced by node 22 (<c>--experimental-strip-types</c>) from the upstream Baileys sources: the reporting
    /// token content and key come from running upstream <c>Utils/reporting-utils.ts</c> unchanged (its <c>./crypto</c> import is replaced by Node's HKDF, and
    /// <c>protococktail</c> by an empty stub), the HMAC expression is that of <c>generateGroupHistoryReportingTokens</c>, the media keys and the encrypted
    /// bundle follow <c>hkdfInfoKey</c> / <c>encryptedStream</c> with Node's crypto, the <c>DeviceProps</c> bytes are encoded from the <c>historySyncConfig</c>
    /// literal read out of upstream <c>Utils/validate-connection.ts</c> with the field numbers of upstream <c>WAProto.proto</c>, and the constants are read out of
    /// <c>Utils/group-history.ts</c> and <c>Types/Mex.ts</c>. The tests ported from the upstream jest suites (<c>group-history*.test.ts</c>,
    /// <c>groups-share-history.test.ts</c>, <c>messages-recv.group-share-history.test.ts</c>, <c>validate-connection.test.ts</c>) keep their names in the comments.
    /// </summary>
    public class M8PartF4Tests
    {
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        internal static readonly JsonNode Golden = JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "f4-golden.json")))!;

        internal const string Group = "120363000000000000@g.us";
        internal const long Now = 1_800_000_000;
        internal const long Day = 24 * 60 * 60;

        internal static byte[] Hex(JsonNode? node) => Convert.FromHexString(node!.GetValue<string>());

        /// <summary>Upstream <c>text()</c> of the group-history tests: a received text message of the group.</summary>
        internal static WebMessageInfo Text(string id, long t, Action<WebMessageInfo>? extra = null)
        {
            var msg = new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = id, Participant = "111@lid" },
                Message = new Message { Conversation = $"msg {id}" },
                MessageTimestamp = (ulong)t,
            };
            extra?.Invoke(msg);
            return msg;
        }

        private static MessageKey Key(string id, bool? fromMe = null, string? participant = null, string? remoteJid = null)
        {
            var key = new MessageKey { Id = id };
            if (fromMe != null) key.FromMe = fromMe.Value;
            if (participant != null) key.Participant = participant;
            if (remoteJid != null) key.RemoteJid = remoteJid;
            return key;
        }

        private static IEnumerable<string> Ids(IEnumerable<WebMessageInfo> messages) => messages.Select(m => m.Key.Id);

        private static GroupHistory History(params WebMessageInfo[] messages) => new() { Messages = messages.ToList() };

        // ================================================================== 1. wire format (GroupHistory wire format)

        [Test]
        public void GroupHistory_PutsMessagesInField1_AsLengthDelimitedWebMessageInfo()
        {
            var info = new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, Id = "A", FromMe = true }, MessageTimestamp = 5 };
            var inner = info.ToByteArray();
            var encoded = GroupHistoryUtil.EncodeGroupHistory(History(info));
            Assert.That(encoded, Is.EqualTo(new byte[] { 0x0a, (byte)inner.Length }.Concat(inner).ToArray()));
        }

        [Test]
        public void GroupHistory_RoundTripsEveryField()
        {
            var history = new GroupHistory
            {
                Messages = [GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("A", Now)), GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("B", Now - 10))],
                UncountedAssociatedMessageLists =
                [
                    new GroupHistoryAssociatedMessageList
                    {
                        Messages = [GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("C", Now))],
                        ParentMessage = new MessageKey { RemoteJid = Group, Id = "A", FromMe = false },
                        AssociationType = (int)AssociationType.MediaAlbum,
                    },
                ],
                CommentMessages = [GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("D", Now))],
                OutOfWindowPinnedMessages = [GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("E", Now - 90 * Day))],
                ThemeMessage = GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("F", Now)),
            };
            var decoded = GroupHistoryUtil.DecodeGroupHistory(GroupHistoryUtil.DecompressGroupHistory(GroupHistoryUtil.CompressGroupHistory(GroupHistoryUtil.EncodeGroupHistory(history))));

            Assert.That(Ids(decoded.Messages), Is.EqualTo(new[] { "A", "B" }));
            Assert.That(decoded.Messages[0].Message.Conversation, Is.EqualTo("msg A"));
            Assert.That(decoded.UncountedAssociatedMessageLists, Has.Count.EqualTo(1));
            Assert.That(decoded.UncountedAssociatedMessageLists![0].Messages[0].Key.Id, Is.EqualTo("C"));
            Assert.That(decoded.UncountedAssociatedMessageLists[0].ParentMessage!.Id, Is.EqualTo("A"));
            Assert.That(decoded.UncountedAssociatedMessageLists[0].AssociationType, Is.EqualTo((int)AssociationType.MediaAlbum));
            Assert.That(decoded.CommentMessages![0].Key.Id, Is.EqualTo("D"));
            Assert.That(decoded.OutOfWindowPinnedMessages![0].Key.Id, Is.EqualTo("E"));
            Assert.That(decoded.ThemeMessage!.Key.Id, Is.EqualTo("F"));
        }

        [Test]
        public void GroupHistory_CompressesWithZlib_LikeFflateZlibSync()
        {
            var raw = GroupHistoryUtil.EncodeGroupHistory(History(GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("A", Now))));
            var compressed = GroupHistoryUtil.CompressGroupHistory(raw);
            Assert.That(compressed[0], Is.EqualTo(0x78), "an RFC 1950 header");
            using var inflated = new MemoryStream();
            using (var zlib = new System.IO.Compression.ZLibStream(new MemoryStream(compressed), System.IO.Compression.CompressionMode.Decompress)) zlib.CopyTo(inflated);
            Assert.That(inflated.ToArray(), Is.EqualTo(raw));
        }

        [Test]
        public void GroupHistory_SkipsUnknownFieldsWhenDecoding()
        {
            var raw = new byte[] { 0x30, 0x01 }.Concat(GroupHistoryUtil.EncodeGroupHistory(History(new WebMessageInfo { Key = new MessageKey { Id = "A" } }))).ToArray();
            Assert.That(Ids(GroupHistoryUtil.DecodeGroupHistory(raw).Messages), Is.EqualTo(new[] { "A" }));
        }

        [Test]
        public void GroupHistory_Constants_MatchUpstream()
        {
            var c = Golden["constants"]!;
            Assert.That(GroupHistoryUtil.GroupHistoryMimetype, Is.EqualTo(c["mimetype"]!.GetValue<string>()));
            Assert.That(GroupHistoryUtil.GroupHistoryMessageCountLimit, Is.EqualTo(c["messageCountLimit"]!.GetValue<int>()));
            Assert.That(GroupHistoryUtil.GroupHistoryTimeLimitSeconds, Is.EqualTo(c["timeLimitSeconds"]!.GetValue<long>()));
            Assert.That(GroupHistoryUtil.GroupHistoryReceiverTimeLimitSeconds, Is.EqualTo(c["receiverTimeLimitSeconds"]!.GetValue<long>()));
            Assert.That(GroupHistoryUtil.GroupHistoryBundleTimeLimitSeconds, Is.EqualTo(c["bundleTimeLimitSeconds"]!.GetValue<long>()));
            Assert.That(GroupHistoryUtil.GroupHistoryMaxDownloadBytes, Is.EqualTo(c["maxDownloadBytes"]!.GetValue<int>()));
            Assert.That(GroupHistoryUtil.GroupHistoryMaxRecords, Is.EqualTo(c["maxRecords"]!.GetValue<int>()));
            Assert.That(GroupHistoryUtil.GroupHistoryMaxInflatedBytes, Is.EqualTo(c["maxInflatedBytes"]!.GetValue<int>()));
            Assert.That(GroupHistoryUtil.GroupHistoryPinLimit, Is.EqualTo(c["pinLimit"]!.GetValue<int>()));
        }

        // ================================================================== 2. selectGroupHistoryMessages

        private static SelectGroupHistoryOptions At(long now, long? limit = null) => new() { Now = now, Limit = limit };

        [Test]
        public void Select_KeepsShareableMessagesOfTheGroupFromTheLast30Days_NewestFirst_AtMost100()
        {
            var messages = new List<WebMessageInfo>
            {
                Text("old", Now - 31 * Day),
                Text("a", Now - 100),
                Text("b", Now - 50),
                Text("other-chat", Now, m => m.Key = new MessageKey { RemoteJid = "1@g.us", Id = "x", FromMe = false, Participant = "1@lid" }),
                Text("reaction", Now, m => m.Message = new Message { ReactionMessage = new Message.Types.ReactionMessage { Text = "x" } }),
                Text("failed", Now, m => m.Status = WebMessageInfo.Types.Status.Error),
                Text("pending", Now, m => { m.Key = new MessageKey { RemoteJid = Group, Id = "pending", FromMe = true }; m.Status = WebMessageInfo.Types.Status.Pending; }),
                Text("expired", Now - 2 * Day, m => { m.EphemeralStartTimestamp = (ulong)(Now - 2 * Day); m.EphemeralDuration = (uint)Day; }),
            };
            Assert.That(Ids(GroupHistoryUtil.SelectGroupHistoryMessages(Group, messages, At(Now))), Is.EqualTo(new[] { "pending", "b", "a" }));

            var many = Enumerable.Range(0, 150).Select(i => Text($"m{i}", Now - i)).ToList();
            var selected = GroupHistoryUtil.SelectGroupHistoryMessages(Group, many, At(Now));
            Assert.That(selected, Has.Count.EqualTo(100));
            Assert.That(selected[0].Key.Id, Is.EqualTo("m0"));
            Assert.That(GroupHistoryUtil.SelectGroupHistoryMessages(Group, many, At(Now, 1000)), Has.Count.EqualTo(100));
            Assert.That(GroupHistoryUtil.SelectGroupHistoryMessages(Group, many, At(Now, 10)), Has.Count.EqualTo(10));
        }

        [Test]
        public void Select_AMessageWithoutAStatusIsNotAFailedOne()
        {
            // in proto2 an unset status reads as ERROR (0); only a status that is set and is ERROR is skipped
            var unset = Text("UNSET", Now - 10);
            Assert.That(unset.HasStatus, Is.False);
            Assert.That(Ids(GroupHistoryUtil.SelectGroupHistoryMessages(Group, [unset], At(Now))), Is.EqualTo(new[] { "UNSET" }));
        }

        [Test]
        public void Select_NeverSharesViewOnceMedia_EvenInsideAnEphemeralWrapper()
        {
            var image = new Message { ImageMessage = new Message.Types.ImageMessage { Mimetype = "image/jpeg" } };
            var messages = new[]
            {
                Text("V1", Now - 100, m => m.Message = new Message { ViewOnceMessage = new Message.Types.FutureProofMessage { Message = image.Clone() } }),
                Text("V2", Now - 100, m => m.Message = new Message { EphemeralMessage = new Message.Types.FutureProofMessage { Message = new Message { ViewOnceMessageV2 = new Message.Types.FutureProofMessage { Message = image.Clone() } } } }),
                Text("V3", Now - 100, m => m.Message = new Message { ImageMessage = new Message.Types.ImageMessage { Mimetype = "image/jpeg", ViewOnce = true } }),
                Text("IMG", Now - 100, m => m.Message = image.Clone()),
            };
            Assert.That(Ids(GroupHistoryUtil.SelectGroupHistoryMessages(Group, messages, At(Now))), Is.EqualTo(new[] { "IMG" }));
        }

        [Test]
        public void Select_NeverSharesGroupStatuses()
        {
            var messages = new[]
            {
                Text("STATUS", Now - 100, m => m.Message = new Message { GroupStatusMessageV2 = new Message.Types.FutureProofMessage { Message = new Message { Conversation = "post" } } }),
                Text("ADDON", Now - 100, m => m.IsGroupStatus = true),
                Text("KEPT", Now - 100),
            };
            Assert.That(Ids(GroupHistoryUtil.SelectGroupHistoryMessages(Group, messages, At(Now))), Is.EqualTo(new[] { "KEPT" }));
        }

        [Test]
        public void Select_ReadsTheDisappearingTimerFromTheContent_WhenTheMessageInfoHasNone()
        {
            WebMessageInfo Ephemeral(string id, long t) => Text(id, t, m => m.Message = new Message { ExtendedTextMessage = new Message.Types.ExtendedTextMessage { Text = id, ContextInfo = new ContextInfo { Expiration = (uint)Day } } });
            var messages = new[] { Ephemeral("expired", Now - 2 * Day), Ephemeral("fresh", Now - 100) };
            Assert.That(Ids(GroupHistoryUtil.SelectGroupHistoryMessages(Group, messages, At(Now))), Is.EqualTo(new[] { "fresh" }));
        }

        [Test]
        public void Select_SharesRevokedMessages_AndOnlyTheSupportedTypes()
        {
            var revoked = Text("REVOKED", Now - 10, m => { m.Message = null; m.MessageStubType = WebMessageInfo.Types.StubType.Revoke; });
            var poll = Text("POLL", Now - 20, m => m.Message = new Message { PollCreationMessageV3 = new Message.Types.PollCreationMessage { Name = "q" } });
            var sticker = Text("STICKER", Now - 30, m => m.Message = new Message { StickerMessage = new Message.Types.StickerMessage() });
            var empty = Text("EMPTY", Now - 40, m => m.Message = new Message { Conversation = "" });
            var protocol = Text("PROTOCOL", Now - 50, m => m.Message = new Message { ProtocolMessage = new Message.Types.ProtocolMessage { Type = Message.Types.ProtocolMessage.Types.Type.EphemeralSetting } });
            Assert.That(Ids(GroupHistoryUtil.SelectGroupHistoryMessages(Group, [revoked, poll, sticker, empty, protocol], At(Now))), Is.EqualTo(new[] { "REVOKED", "POLL", "STICKER" }));
        }

        // ================================================================== 3. toGroupHistoryWebMessageInfo

        [Test]
        public void ToGroupHistoryWebMessageInfo_DropsReceiptsAndOtherLocalState()
        {
            var info = GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("A", Now, m =>
            {
                m.UserReceipt.Add(new UserReceipt { UserJid = "2@lid", ReadTimestamp = Now });
                m.Status = WebMessageInfo.Types.Status.Read;
                m.Starred = true;
                m.Reactions.Add(new Reaction { Key = new MessageKey { Id = "r" }, Text = "x" });
            }));

            Assert.That(info.UserReceipt, Is.Empty);
            Assert.That(info.HasStarred, Is.False);
            Assert.That(info.Status, Is.EqualTo(WebMessageInfo.Types.Status.Pending));
            Assert.That(info.Participant, Is.EqualTo("111@lid"));
            Assert.That(info.Reactions, Has.Count.EqualTo(1));
            Assert.That(info.Key.FromMe, Is.False);
        }

        [Test]
        public void ToGroupHistoryWebMessageInfo_KeepsTheFieldsWaWebWrites()
        {
            var info = GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("A", Now, m =>
            {
                m.EphemeralStartTimestamp = 5;
                m.EphemeralDuration = 6;
                m.RevokeMessageTimestamp = 7;
                m.PollUpdates.Add(new PollUpdate { PollUpdateMessageKey = new MessageKey { Id = "v" } });
                m.PinInChat = new PinInChat { Key = new MessageKey { Id = "p" } };
                m.EventResponses.Add(new EventResponse { EventResponseMessageKey = new MessageKey { Id = "e" } });
                m.KeepInChat = new KeepInChat { KeepType = KeepType.KeepForAll };
                m.MessageSecret = ByteString.CopyFrom(new byte[32]);
                m.CommentMetadata = new CommentMetadata { CommentParentKey = new MessageKey { Id = "c" } };
                m.Starred = true;
            }));

            Assert.That((info.EphemeralStartTimestamp, info.EphemeralDuration, info.RevokeMessageTimestamp), Is.EqualTo((5ul, 6u, 7ul)));
            Assert.That(info.PollUpdates, Has.Count.EqualTo(1));
            Assert.That(info.PinInChat.Key.Id, Is.EqualTo("p"));
            Assert.That(info.EventResponses, Has.Count.EqualTo(1));
            Assert.That(info.KeepInChat.KeepType, Is.EqualTo(KeepType.KeepForAll));
            Assert.That(info.MessageSecret.Length, Is.EqualTo(32));
            Assert.That(info.CommentMetadata.CommentParentKey.Id, Is.EqualTo("c"));
            Assert.That(info.HasStarred, Is.False);

            var own = GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("B", Now, m => m.Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "B", Participant = "ignored@lid" }));
            Assert.That(own.Key.HasParticipant, Is.False, "an own message names no author");
            Assert.That(own.HasParticipant, Is.False);
        }

        // ================================================================== 4. validateMessageHistoryBundle

        private static Message.Types.MessageHistoryBundle ValidBundle()
        {
            var bundle = new Message.Types.MessageHistoryBundle
            {
                Mimetype = GroupHistoryUtil.GroupHistoryMimetype,
                FileSha256 = ByteString.CopyFrom(new byte[32]),
                FileEncSha256 = ByteString.CopyFrom(new byte[32]),
                MediaKey = ByteString.CopyFrom(new byte[32]),
                MessageHistoryMetadata = new Message.Types.MessageHistoryMetadata { OldestMessageTimestampInWindow = 1, MessageCount = 1 },
            };
            bundle.MessageHistoryMetadata.HistoryReceivers.Add("2@lid");
            return bundle;
        }

        [Test]
        public void Validate_AcceptsAWellFormedBundle() => Assert.DoesNotThrow(() => GroupHistoryUtil.ValidateMessageHistoryBundle(ValidBundle()));

        [TestCase("mimetype")]
        [TestCase("mediaKey")]
        [TestCase("fileSha256")]
        [TestCase("fileEncSha256")]
        [TestCase("historyReceivers")]
        [TestCase("oldest")]
        [TestCase("messageCount")]
        [TestCase("metadata")]
        public void Validate_RejectsABadPart(string part)
        {
            var bundle = ValidBundle();
            switch (part)
            {
                case "mimetype": bundle.Mimetype = "text/plain"; break;
                case "mediaKey": bundle.MediaKey = ByteString.CopyFrom(new byte[16]); break;
                case "fileSha256": bundle.FileSha256 = ByteString.Empty; break;
                case "fileEncSha256": bundle.FileEncSha256 = ByteString.CopyFrom(new byte[31]); break;
                case "historyReceivers": bundle.MessageHistoryMetadata.HistoryReceivers.Clear(); break;
                case "oldest": bundle.MessageHistoryMetadata.ClearOldestMessageTimestampInWindow(); break;
                case "messageCount": bundle.MessageHistoryMetadata.MessageCount = 0; break;
                case "metadata": bundle.MessageHistoryMetadata = null; break;
            }

            var ex = Assert.Throws<Boom>(() => GroupHistoryUtil.ValidateMessageHistoryBundle(bundle))!;
            Assert.That(ex.Message, Does.StartWith("invalid message history"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
        }

        [Test]
        public void IsGroupHistoryReceiver_FindsMeByUser_IgnoringTheDevice()
        {
            var metadata = ValidBundle().MessageHistoryMetadata;
            Assert.That(GroupHistoryUtil.IsGroupHistoryReceiver(metadata, ["1:3@s.whatsapp.net", "2:5@lid"]), Is.True);
            Assert.That(GroupHistoryUtil.IsGroupHistoryReceiver(metadata, ["1:3@s.whatsapp.net"]), Is.False);
            Assert.That(GroupHistoryUtil.IsGroupHistoryReceiver(metadata, [null, ""]), Is.False);
            Assert.That(GroupHistoryUtil.IsGroupHistoryReceiver(null, ["2@lid"]), Is.False);
        }

        // ================================================================== 5. processGroupHistoryBundle

        private static WebMessageInfo BundleMessage(string participant = "555@lid", string id = "BUNDLE") => new()
        {
            Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = id, Participant = participant },
        };

        private static List<WebMessageInfo> Process(GroupHistory history, string meId = "1@s.whatsapp.net", string? meLid = null, WebMessageInfo? bundle = null)
            => GroupHistoryUtil.ProcessGroupHistoryBundle(bundle ?? BundleMessage(), history, meId, meLid, Now);

        [Test]
        public void Process_RewritesKeysRelativeToTheBundle_AndMarksEachMessage()
        {
            var history = History(
                new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "S" }, MessageTimestamp = Now, Message = new Message { Conversation = "s" } },
                new WebMessageInfo { Key = new MessageKey { RemoteJid = "evil@g.us", FromMe = false, Id = "O", Participant = "777@lid" }, MessageTimestamp = Now - 1, Message = new Message { Conversation = "o" } },
                new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = "M", Participant = "2@lid" }, MessageTimestamp = Now - 2, Message = new Message { Conversation = "m" } });
            var result = Process(history, "1:3@s.whatsapp.net", "2:3@lid");

            Assert.That(result.Select(m => m.Key), Is.EqualTo(new[]
            {
                Key("S", false, "555@lid", Group),
                Key("O", false, "777@lid", Group),
                Key("M", true, "2@lid", Group),
            }));
            Assert.That(result[0].GroupHistoryIndividualMessageInfo.BundleMessageKey, Is.EqualTo(Key("BUNDLE", false, "555@lid", Group)));
            Assert.That(result[0].GroupHistoryIndividualMessageInfo.EditedAfterReceivedAsHistory, Is.False);
            Assert.That(result.Select(m => m.Participant), Is.EqualTo(new[] { "555@lid", "777@lid", "2@lid" }));
            Assert.That(result.Select(m => m.Status), Is.EqualTo(new[] { WebMessageInfo.Types.Status.Read, WebMessageInfo.Types.Status.Read, WebMessageInfo.Types.Status.ServerAck }));
        }

        [Test]
        public void Process_RefusesABundleThatIsNotFromAGroupOrHasNoSender()
        {
            var notGroup = new WebMessageInfo { Key = new MessageKey { RemoteJid = "1@s.whatsapp.net", Id = "B", Participant = "1@lid" } };
            Assert.That(Assert.Throws<Boom>(() => Process(History(), bundle: notGroup))!.Message, Is.EqualTo("group history bundle is not from a group"));
            var noSender = new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, Id = "B" } };
            Assert.That(Assert.Throws<Boom>(() => Process(History(), bundle: noSender))!.Message, Is.EqualTo("group history bundle has no sender"));
            var sender = new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, Id = "B" }, Participant = "9@lid" };
            Assert.DoesNotThrow(() => Process(History(), bundle: sender), "the message's own participant names the sender too");
        }

        [Test]
        public void Process_DropsExpiredDisappearingMessages_AndMessagesOlderThanTheReceiverWindow()
        {
            var history = new GroupHistory
            {
                Messages =
                [
                    new WebMessageInfo { Key = Key("expired", true), MessageTimestamp = (ulong)(Now - 2 * Day), EphemeralDuration = (uint)Day },
                    new WebMessageInfo { Key = Key("ancient", true), MessageTimestamp = (ulong)(Now - 91 * Day) },
                    new WebMessageInfo { Key = Key("ok", true), MessageTimestamp = (ulong)(Now - Day) },
                ],
                OutOfWindowPinnedMessages = [new WebMessageInfo { Key = Key("pinned", true), MessageTimestamp = (ulong)(Now - 200 * Day) }],
            };
            Assert.That(Ids(Process(history)), Is.EqualTo(new[] { "ok", "pinned" }));
        }

        [Test]
        public void Process_DropsAMessageWhoseContentTimerHasExpired()
        {
            var history = History(
                new WebMessageInfo
                {
                    Key = Key("expired", true),
                    MessageTimestamp = (ulong)(Now - 2 * Day),
                    Message = new Message { ExtendedTextMessage = new Message.Types.ExtendedTextMessage { Text = "x", ContextInfo = new ContextInfo { Expiration = (uint)Day } } },
                },
                new WebMessageInfo { Key = Key("ok", true), MessageTimestamp = (ulong)(Now - Day) });
            Assert.That(Ids(Process(history)), Is.EqualTo(new[] { "ok" }));
        }

        [Test]
        public void Process_DropsAgeCheckedRecordsWithoutATimestamp_ButKeepsPinsAndTheTheme()
        {
            var history = new GroupHistory
            {
                Messages = [new WebMessageInfo { Key = Key("no-time", true) }, new WebMessageInfo { Key = Key("ok", true), MessageTimestamp = (ulong)Now }],
                OutOfWindowPinnedMessages = [new WebMessageInfo { Key = Key("pin", true) }],
                ThemeMessage = new WebMessageInfo { Key = Key("theme", true) },
            };
            Assert.That(Ids(Process(history)).OrderBy(x => x, StringComparer.Ordinal), Is.EqualTo(new[] { "ok", "pin", "theme" }));
        }

        [Test]
        public void Process_RewritesEmbeddedVoteReactionEventResponseAndPinKeysForMe()
        {
            var poll = new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "POLL" },
                MessageTimestamp = (ulong)Now,
                Message = new Message { PollCreationMessage = new Message.Types.PollCreationMessage { Name = "q", Options = { new Message.Types.PollCreationMessage.Types.Option { OptionName = "a" } } } },
            };
            poll.PollUpdates.Add(new PollUpdate { PollUpdateMessageKey = new MessageKey { RemoteJid = Group, FromMe = true, Id = "V1" } });
            poll.PollUpdates.Add(new PollUpdate { PollUpdateMessageKey = new MessageKey { RemoteJid = Group, FromMe = false, Id = "V2", Participant = "2@lid" } });
            poll.PollUpdates.Add(new PollUpdate { PollUpdateMessageKey = new MessageKey { RemoteJid = Group, FromMe = false, Id = "V3", Participant = "9@lid" } });
            poll.Reactions.Add(new Reaction { Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "R1" }, Text = "x" });
            poll.EventResponses.Add(new EventResponse { EventResponseMessageKey = new MessageKey { RemoteJid = Group, FromMe = true, Id = "E1" } });
            poll.PinInChat = new PinInChat { Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = "P1", Participant = "2@lid" } };

            var imported = Process(History(poll), "1:3@s.whatsapp.net", "2:3@lid").Single();

            Assert.That(imported.PollUpdates.Select(u => u.PollUpdateMessageKey), Is.EqualTo(new[]
            {
                Key("V1", false, "555@lid", Group),
                Key("V2", true, "2@lid", Group),
                Key("V3", false, "9@lid", Group),
            }));
            Assert.That(imported.Reactions[0].Key, Is.EqualTo(Key("R1", false, "555@lid", Group)));
            Assert.That(imported.EventResponses[0].EventResponseMessageKey, Is.EqualTo(Key("E1", false, "555@lid", Group)));
            Assert.That(imported.PinInChat.Key, Is.EqualTo(Key("P1", true, "2@lid", Group)));
        }

        [Test]
        public void Process_RewritesTheTargetKeysOfVotesAndEventResponsesInTheContent()
        {
            var vote = new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = "VOTE", Participant = "9@lid" },
                MessageTimestamp = (ulong)Now,
                Message = new Message { PollUpdateMessage = new Message.Types.PollUpdateMessage { PollCreationMessageKey = new MessageKey { RemoteJid = Group, FromMe = true, Id = "POLL" } } },
            };
            var response = new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = "RESP", Participant = "9@lid" },
                MessageTimestamp = (ulong)(Now - 1),
                Message = new Message { EncEventResponseMessage = new Message.Types.EncEventResponseMessage { EventCreationMessageKey = new MessageKey { RemoteJid = Group, FromMe = false, Id = "EVENT", Participant = "2@lid" } } },
            };
            var imported = Process(History(vote, response), "1:3@s.whatsapp.net", "2:3@lid");

            Assert.That(imported[0].Message.PollUpdateMessage.PollCreationMessageKey, Is.EqualTo(Key("POLL", false, "555@lid", Group)));
            Assert.That(imported[1].Message.EncEventResponseMessage.EventCreationMessageKey, Is.EqualTo(Key("EVENT", true, "2@lid", Group)));
        }

        [Test]
        public void Process_RewritesTheAssociationParentKeyWithTheChildsAuthor()
        {
            var child = new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "CHILD" },
                MessageTimestamp = (ulong)Now,
                Message = new Message
                {
                    ImageMessage = new Message.Types.ImageMessage(),
                    MessageContextInfo = new MessageContextInfo { MessageAssociation = new MessageAssociation { AssociationType = AssociationType.MediaAlbum, ParentMessageKey = new MessageKey { RemoteJid = Group, FromMe = true, Id = "ALBUM" } } },
                },
            };
            var imported = Process(History(child)).Single();
            Assert.That(imported.Message.MessageContextInfo.MessageAssociation.ParentMessageKey, Is.EqualTo(Key("ALBUM", false, "555@lid", Group)));
        }

        [Test]
        public void Process_SameIdFromAnotherAuthorIsAnotherMessage_ButARepeatIsDropped()
        {
            WebMessageInfo Msg(string participant, string text) => new()
            {
                Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = "SAME", Participant = participant },
                MessageTimestamp = (ulong)Now,
                Message = new Message { Conversation = text },
            };
            var imported = Process(History(Msg("1@lid", "a"), Msg("2@lid", "b"), Msg("1@lid", "again")));
            Assert.That(imported.Select(m => m.Message.Conversation).OrderBy(x => x, StringComparer.Ordinal), Is.EqualTo(new[] { "a", "b" }));
        }

        // ================================================================== 6. size limits

        [Test]
        public void Limits_ABundleWithTooManyRecordsIsRefused()
        {
            var encoded = GroupHistoryUtil.EncodeGroupHistory(History(Enumerable.Range(0, GroupHistoryUtil.GroupHistoryMaxRecords + 1).Select(_ => new WebMessageInfo { Key = new MessageKey { Id = "x" } }).ToArray()));
            var ex = Assert.Throws<Boom>(() => GroupHistoryUtil.DecodeGroupHistory(encoded))!;
            Assert.That(ex.Message, Does.Contain("too many records"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(413));

            var exactly = GroupHistoryUtil.EncodeGroupHistory(History(Enumerable.Range(0, GroupHistoryUtil.GroupHistoryMaxRecords).Select(_ => new WebMessageInfo { Key = new MessageKey { Id = "x" } }).ToArray()));
            Assert.That(GroupHistoryUtil.DecodeGroupHistory(exactly).Messages, Has.Count.EqualTo(GroupHistoryUtil.GroupHistoryMaxRecords));
        }

        [Test]
        public void Limits_ABundleThatInflatesBeyondTheLimitIsRefused()
        {
            var bomb = GroupHistoryUtil.CompressGroupHistory(new byte[1024 * 1024]);
            var ex = Assert.Throws<Boom>(() => GroupHistoryUtil.DecompressGroupHistory(bomb, 1024))!;
            Assert.That(ex.Message, Does.Contain("inflates beyond the size limit"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(413));
            Assert.That(GroupHistoryUtil.DecompressGroupHistory(bomb), Has.Length.EqualTo(1024 * 1024));
        }

        [Test]
        public void Limits_InvalidZlibDataIsABadRequest()
        {
            var ex = Assert.Throws<Boom>(() => GroupHistoryUtil.DecompressGroupHistory([1, 2, 3, 4, 5, 6, 7, 8]))!;
            Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
        }

        // ================================================================== 7. downloadGroupHistoryBundle

        internal sealed class ScriptedHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            public List<string> Urls { get; } = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                lock (Urls) Urls.Add(request.RequestUri!.ToString());
                return await respond(request).ConfigureAwait(false);
            }
        }

        /// <summary>An encrypted bundle: the downloadable bytes and the MessageHistoryBundle that points at them.</summary>
        internal static async Task<(Message.Types.MessageHistoryBundle Bundle, byte[] Body)> MakeBundleAsync(GroupHistory history, IEnumerable<string> receivers, long messageCount = 1)
        {
            var plain = GroupHistoryUtil.CompressGroupHistory(GroupHistoryUtil.EncodeGroupHistory(history));
            await using var encrypted = await MediaMessageUtil.EncryptedStreamAsync(new MemoryStream(plain), "group-history");
            using var body = new MemoryStream();
            await encrypted.EncWriteStream.CopyToAsync(body);
            var metadata = new Message.Types.MessageHistoryMetadata { OldestMessageTimestampInWindow = Now - 120, MessageCount = messageCount };
            metadata.HistoryReceivers.AddRange(receivers);
            return (new Message.Types.MessageHistoryBundle
            {
                Mimetype = GroupHistoryUtil.GroupHistoryMimetype,
                DirectPath = "/v/t62.1-24/1_2_n.enc?ccb=11-4",
                MediaKey = ByteString.CopyFrom(encrypted.MediaKey),
                FileSha256 = ByteString.CopyFrom(encrypted.FileSha256),
                FileEncSha256 = ByteString.CopyFrom(encrypted.FileEncSha256),
                MediaKeyTimestamp = Now,
                MessageHistoryMetadata = metadata,
            }, body.ToArray());
        }

        [Test]
        public async Task Download_DecryptsWithTheGroupHistoryKeys_InflatesAndDecodes()
        {
            var (bundle, body) = await MakeBundleAsync(History(GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("A", Now))), ["2@lid"]);
            var handler = new ScriptedHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }));
            var history = await GroupHistoryUtil.DownloadGroupHistoryBundle(bundle, null, new HttpClient(handler));

            Assert.That(history.Messages.Select(m => m.Message.Conversation), Is.EqualTo(new[] { "msg A" }));
            Assert.That(handler.Urls, Is.EqualTo(new[] { "https://mmg.whatsapp.net/v/t62.1-24/1_2_n.enc?ccb=11-4" }));
        }

        [Test]
        public async Task Download_UsesTheGivenMediaHost()
        {
            var (bundle, body) = await MakeBundleAsync(History(GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("A", Now))), ["2@lid"]);
            var handler = new ScriptedHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }));
            await GroupHistoryUtil.DownloadGroupHistoryBundle(bundle, new MediaDownloadOptions { Host = "media-xyz.whatsapp.net" }, new HttpClient(handler));
            Assert.That(handler.Urls.Single(), Does.StartWith("https://media-xyz.whatsapp.net/v/t62.1-24/"));
        }

        [Test]
        public async Task Download_RefusesATamperedBundle()
        {
            var (bundle, body) = await MakeBundleAsync(History(GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text("A", Now))), ["2@lid"]);
            var tampered = (byte[])body.Clone();
            tampered[0] ^= 1;
            var handler = new ScriptedHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tampered) }));
            Assert.ThrowsAsync<Boom>(() => GroupHistoryUtil.DownloadGroupHistoryBundle(bundle, null, new HttpClient(handler)));

            // the decrypted bytes hash to something else than the bundle says
            var wrongHash = bundle.Clone();
            wrongHash.FileSha256 = ByteString.CopyFrom(new byte[32]);
            var good = new ScriptedHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }));
            var ex = Assert.ThrowsAsync<Boom>(() => GroupHistoryUtil.DownloadGroupHistoryBundle(wrongHash, null, new HttpClient(good)))!;
            Assert.That(ex.Message, Is.EqualTo("group history bundle fileSha256 mismatch"));
        }

        [Test]
        public async Task Download_RefusesAnInvalidBundleBeforeFetching()
        {
            var (bundle, _) = await MakeBundleAsync(History(), ["2@lid"]);
            bundle.Mimetype = "text/plain";
            var handler = new ScriptedHandler(_ => throw new InvalidOperationException("must not fetch"));
            Assert.ThrowsAsync<Boom>(() => GroupHistoryUtil.DownloadGroupHistoryBundle(bundle, null, new HttpClient(handler)));
            Assert.That(handler.Urls, Is.Empty);
        }

        [Test]
        public async Task Download_RefusesAnOversizedBundleWhileDownloading()
        {
            var plain = new byte[GroupHistoryUtil.GroupHistoryMaxDownloadBytes + 64];
            RandomNumberGenerator.Fill(plain);
            await using var encrypted = await MediaMessageUtil.EncryptedStreamAsync(new MemoryStream(plain), "group-history");
            using var body = new MemoryStream();
            await encrypted.EncWriteStream.CopyToAsync(body);
            var metadata = new Message.Types.MessageHistoryMetadata { OldestMessageTimestampInWindow = 1, MessageCount = 1 };
            metadata.HistoryReceivers.Add("2@lid");
            var bundle = new Message.Types.MessageHistoryBundle
            {
                Mimetype = GroupHistoryUtil.GroupHistoryMimetype,
                DirectPath = "/v/t62.1-24/big.enc",
                MediaKey = ByteString.CopyFrom(encrypted.MediaKey),
                FileSha256 = ByteString.CopyFrom(encrypted.FileSha256),
                FileEncSha256 = ByteString.CopyFrom(encrypted.FileEncSha256),
                MessageHistoryMetadata = metadata,
            };
            var handler = new ScriptedHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body.ToArray()) }));
            var ex = Assert.ThrowsAsync<Boom>(() => GroupHistoryUtil.DownloadGroupHistoryBundle(bundle, null, new HttpClient(handler)))!;
            Assert.That(ex.Message, Is.EqualTo("group history bundle exceeds the download size limit"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(413));
        }

        // ================================================================== 8. reporting tokens

        [Test]
        public void ReportingTokens_MatchUpstream_ContentKeyAndToken()
        {
            var secret = Hex(Golden["reporting"]!["secretHex"]);
            foreach (var c in Golden["reporting"]!["cases"]!.AsArray())
            {
                var name = c!["name"]!.GetValue<string>();
                var message = Hex(c["messageHex"]);
                var content = ReportingUtils.GetReportingTokenContent(message);
                Assert.That(content == null ? null : Convert.ToHexString(content).ToLowerInvariant(), Is.EqualTo(c["contentHex"]?.GetValue<string>()), name + " content");

                var key = ReportingUtils.GetReportingTokenKey(secret, c["stanzaId"]!.GetValue<string>(), c["senderJid"]!.GetValue<string>(), c["groupJid"]!.GetValue<string>());
                Assert.That(Convert.ToHexString(key).ToLowerInvariant(), Is.EqualTo(c["keyHex"]!.GetValue<string>()), name + " key");
            }
        }

        [Test]
        public void ReportingTokens_OnePerBundledMessage_FromTheBundleSecret()
        {
            var secret = Hex(Golden["reporting"]!["secretHex"]);
            var conversation = Golden["reporting"]!["cases"]!.AsArray().First(c => c!["name"]!.GetValue<string>() == "conversation")!;
            // the golden case was computed for this stanza id; the bundle carries a message with that text under the same id
            var stanzaId = conversation["stanzaId"]!.GetValue<string>();
            var info = new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = stanzaId, Participant = "111@lid" }, Message = new Message { Conversation = "msg A" }, MessageTimestamp = Now };
            var encoded = GroupHistoryUtil.EncodeGroupHistory(new GroupHistory
            {
                Messages = [GroupHistoryUtil.ToGroupHistoryWebMessageInfo(info)],
                OutOfWindowPinnedMessages = [new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, Id = "NOCONTENT", FromMe = true } }],
            });
            var tokens = GroupHistoryUtil.GenerateGroupHistoryReportingTokens(encoded, secret, conversation["senderJid"]!.GetValue<string>(), Group);

            Assert.That(tokens.Select(t => t.StanzaId), Is.EqualTo(new[] { stanzaId, "NOCONTENT" }));
            Assert.That(tokens[1].ReportingToken, Is.Null);
            Assert.That(tokens[1].Version, Is.Null);
            Assert.That(Convert.ToHexString(tokens[0].ReportingToken!).ToLowerInvariant(), Is.EqualTo(conversation["tokenHex"]!.GetValue<string>()));
            Assert.That(tokens[0].Version, Is.EqualTo(Golden["constants"]!["reportingTokenVersion"]!.GetValue<int>()));

            var node = GroupHistoryUtil.BuildGroupHistoryReportingNode(tokens)!;
            Assert.That(node.tag, Is.EqualTo("reporting"));
            var children = (BinaryNode[])node.content;
            Assert.That(children.Select(c => (c.tag, c.getattr("id"), c.content != null)), Is.EqualTo(new[] { ("message", stanzaId, true), ("message", "NOCONTENT", false) }));
            var token = ((BinaryNode[])children[0].content).Single();
            Assert.That((token.tag, token.getattr("v")), Is.EqualTo(("reporting_token", "2")));
            Assert.That(token.content, Is.EqualTo(tokens[0].ReportingToken));
            Assert.That(GroupHistoryUtil.BuildGroupHistoryReportingNode([]), Is.Null);
        }

        [Test]
        public void ReportingTokens_ReadMessagesListsCommentsAndPins_NotTheTheme()
        {
            WebMessageInfo Info(string id) => GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text(id, Now));
            var encoded = GroupHistoryUtil.EncodeGroupHistory(new GroupHistory
            {
                Messages = [Info("M1"), Info("M2")],
                UncountedAssociatedMessageLists = [new GroupHistoryAssociatedMessageList { Messages = [Info("L1")], AssociationType = 20 }],
                CommentMessages = [Info("C1")],
                OutOfWindowPinnedMessages = [Info("P1")],
                ThemeMessage = Info("T1"),
            });
            var tokens = GroupHistoryUtil.GenerateGroupHistoryReportingTokens(encoded, new byte[32], "999@lid", Group);
            Assert.That(tokens.Select(t => t.StanzaId), Is.EqualTo(new[] { "M1", "M2", "L1", "C1", "P1" }));
        }

        // ================================================================== 9. out-of-window pins, comments, theme

        [Test]
        public void Pins_PicksTheLatestPinWhenOlderThanTheWindow_NotMedia_NotAlreadyShared()
        {
            var oldText = Text("PIN", Now - 60 * Day);
            var oldImage = Text("IMG", Now - 60 * Day, m => m.Message = new Message { ImageMessage = new Message.Types.ImageMessage { Mimetype = "image/jpeg" } });
            var recent = Text("RECENT", Now - Day);

            Assert.That(Ids(GroupHistoryUtil.SelectOutOfWindowPinnedMessages(Group, [oldText], [recent], At(Now))), Is.EqualTo(new[] { "PIN" }));
            Assert.That(GroupHistoryUtil.SelectOutOfWindowPinnedMessages(Group, [oldImage], [recent], At(Now)), Is.Empty);
            Assert.That(GroupHistoryUtil.SelectOutOfWindowPinnedMessages(Group, [recent], [recent], At(Now)), Is.Empty);
            // only the most recent pin is considered (pinned_messages_m2_pin_max = 1)
            Assert.That(GroupHistoryUtil.SelectOutOfWindowPinnedMessages(Group, [oldImage, oldText], [], At(Now)), Is.Empty);
        }

        [Test]
        public void Pins_AKeptPinKeepsItsIdentity_WhenAnInWindowMessageHasTheSameIdByAnotherAuthor()
        {
            var pin = Text("SAME", Now - 60 * Day, m => m.Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = "SAME", Participant = "2@lid" });
            var recent = Text("SAME", Now - Day);
            Assert.That(GroupHistoryUtil.SelectOutOfWindowPinnedMessages(Group, [pin], [recent], At(Now)), Has.Count.EqualTo(1));
        }

        [Test]
        public void Pins_SkipsAPinWhoseDisappearingTimerHasRunOut_UnlessKept()
        {
            var expired = Text("PIN", Now - 60 * Day, m => m.EphemeralDuration = (uint)(7 * Day));
            Assert.That(GroupHistoryUtil.SelectOutOfWindowPinnedMessages(Group, [expired], [], At(Now)), Is.Empty);
            var kept = Text("PIN", Now - 60 * Day, m => { m.EphemeralDuration = (uint)(7 * Day); m.KeepInChat = new KeepInChat { KeepType = KeepType.KeepForAll }; });
            Assert.That(GroupHistoryUtil.SelectOutOfWindowPinnedMessages(Group, [kept], [], At(Now)), Has.Count.EqualTo(1));
            var undone = Text("PIN", Now - 60 * Day, m => { m.EphemeralDuration = (uint)(7 * Day); m.KeepInChat = new KeepInChat { KeepType = KeepType.UndoKeepForAll }; });
            Assert.That(GroupHistoryUtil.SelectOutOfWindowPinnedMessages(Group, [undone], [], At(Now)), Is.Empty);
        }

        [Test]
        public void Process_ResolvesAnIdOnlyCommentParentToTheBundledMessage_AndReturnsEverythingNewestFirst()
        {
            var history = new GroupHistory
            {
                Messages =
                [
                    new WebMessageInfo { Key = Key("M", false, "666@lid"), MessageTimestamp = (ulong)(Now - 100) },
                    new WebMessageInfo { Key = Key("N", false, "666@lid"), MessageTimestamp = (ulong)(Now - 10) },
                ],
                CommentMessages =
                [
                    new WebMessageInfo
                    {
                        Key = Key("C", false, "777@lid"),
                        MessageTimestamp = (ulong)(Now - 50),
                        CommentMetadata = new CommentMetadata { CommentParentKey = new MessageKey { Id = "M" } },
                    },
                ],
            };
            var result = Process(history);
            Assert.That(Ids(result), Is.EqualTo(new[] { "N", "C", "M" }));
            Assert.That(result[1].CommentMetadata.CommentParentKey, Is.EqualTo(Key("M", false, "666@lid", Group)));
        }

        [Test]
        public void Process_ImportsCommentsAndTheThemeMessageWithTheBundledMessages()
        {
            var history = new GroupHistory
            {
                Messages = [new WebMessageInfo { Key = Key("M", true), MessageTimestamp = (ulong)Now }],
                CommentMessages =
                [
                    new WebMessageInfo
                    {
                        Key = Key("C", false, "777@lid"),
                        MessageTimestamp = (ulong)Now,
                        CommentMetadata = new CommentMetadata { CommentParentKey = new MessageKey { FromMe = true, Id = "M" } },
                    },
                ],
                ThemeMessage = new WebMessageInfo { Key = Key("T", true), MessageTimestamp = (ulong)(Now - 365 * Day) },
            };
            var result = Process(history);
            Assert.That(Ids(result), Is.EqualTo(new[] { "M", "C", "T" }));
            // M was sent by the bundle sender, so the comment's parent key is rewritten like the parent's own key
            Assert.That(result[1].CommentMetadata.CommentParentKey, Is.EqualTo(Key("M", false, "555@lid", Group)));
        }

        // ================================================================== 10. poll add-option lists

        private static Message.Types.PollAddOptionMessage PollAddOption(MessageKey? poll = null) => new()
        {
            PollCreationMessageKey = poll ?? new MessageKey { RemoteJid = Group, FromMe = true, Id = "POLL" },
            AddOption = new Message.Types.PollCreationMessage.Types.Option { OptionName = "Friday", OptionHash = "abc" },
        };

        private static WebMessageInfo OptionMessage(string id, MessageKey parent, string remoteJid = Group, string participant = "777@lid", long t = Now, Message.Types.PollAddOptionMessage? option = null) => new()
        {
            Key = new MessageKey { RemoteJid = remoteJid, FromMe = false, Id = id, Participant = participant },
            MessageTimestamp = (ulong)t,
            Message = new Message
            {
                PollAddOptionMessage = option ?? PollAddOption(),
                MessageContextInfo = new MessageContextInfo { MessageAssociation = new MessageAssociation { AssociationType = AssociationType.PollAddOption, ParentMessageKey = parent } },
            },
        };

        private static WebMessageInfo PollMessage(string id, bool fromMe, string? participant = null)
        {
            var key = new MessageKey { RemoteJid = Group, FromMe = fromMe, Id = id };
            if (participant != null) key.Participant = participant;
            return Text(id, Now, m =>
            {
                m.Key = key;
                m.Message = new Message { PollCreationMessage = new Message.Types.PollCreationMessage { Name = "q", Options = { new Message.Types.PollCreationMessage.Types.Option { OptionName = "a" } } } };
            });
        }

        [Test]
        public void PollAddOption_IsMessageField121_OnTheWire()
        {
            // upstream hand codes the message because protococktail drops field 121; the proto of this library has it, so it round trips natively
            var msg = OptionMessage("OPT", new MessageKey { RemoteJid = Group, FromMe = true, Id = "POLL" });
            var decoded = WebMessageInfo.Parser.ParseFrom(msg.ToByteArray());
            Assert.That(decoded.Message.PollAddOptionMessage.AddOption.OptionName, Is.EqualTo("Friday"));
            Assert.That(decoded.Message.PollAddOptionMessage.AddOption.OptionHash, Is.EqualTo("abc"));
            Assert.That(decoded.Message.PollAddOptionMessage.PollCreationMessageKey.Id, Is.EqualTo("POLL"));
            // Message field 121 as a length-delimited key: (121 << 3) | 2 = 970 = 0xca 0x07
            Assert.That(msg.Message.ToByteArray().AsSpan().IndexOf(new byte[] { 0xca, 0x07 }), Is.GreaterThanOrEqualTo(0));
        }

        [Test]
        public void PollAddOption_RoundTripsInAListAndImportsWithTheParentKeyRewritten()
        {
            var poll = PollMessage("POLL", true);
            var parent = new MessageKey { RemoteJid = Group, FromMe = true, Id = "POLL" };
            var option = OptionMessage("OPT", parent);
            var orphan = OptionMessage("ORPHAN", new MessageKey { Id = "OTHER" });

            var lists = GroupHistoryUtil.BuildPollAddOptionLists([poll], [option, orphan]);
            Assert.That(lists, Has.Count.EqualTo(1));
            var encoded = GroupHistoryUtil.EncodeGroupHistory(new GroupHistory { Messages = [GroupHistoryUtil.ToGroupHistoryWebMessageInfo(poll)], UncountedAssociatedMessageLists = lists });
            Assert.That(encoded.AsSpan().IndexOf(new byte[] { 0xca, 0x07 }), Is.GreaterThanOrEqualTo(0));

            var decoded = GroupHistoryUtil.DecodeGroupHistory(encoded);
            Assert.That(decoded.UncountedAssociatedMessageLists![0].AssociationType, Is.EqualTo(20));
            Assert.That(decoded.UncountedAssociatedMessageLists[0].Messages[0].Message.PollAddOptionMessage.AddOption.OptionName, Is.EqualTo("Friday"));

            var imported = Process(decoded);
            var added = imported.Single(m => m.Key.Id == "OPT");
            Assert.That(added.Message.PollAddOptionMessage.AddOption.OptionName, Is.EqualTo("Friday"));
            Assert.That(added.Message.MessageContextInfo.MessageAssociation.ParentMessageKey, Is.EqualTo(Key("POLL", false, "555@lid", Group)));
            Assert.That(added.Message.PollAddOptionMessage.PollCreationMessageKey, Is.EqualTo(Key("POLL", false, "555@lid", Group)));

            var tokens = GroupHistoryUtil.GenerateGroupHistoryReportingTokens(encoded, new byte[32], "999@lid", Group);
            Assert.That(tokens.Select(t => t.StanzaId), Is.EqualTo(new[] { "POLL", "OPT" }));
        }

        [Test]
        public void PollAddOption_GoesInTheListOfThePollWithTheSameGroupIdAndAuthor()
        {
            var pollA = PollMessage("POLL", false, "1@lid");
            var pollB = PollMessage("POLL", false, "2@lid");
            WebMessageInfo Option(string id, string remoteJid, string participant)
                => OptionMessage(id, new MessageKey { RemoteJid = remoteJid, FromMe = false, Id = "POLL", Participant = participant }, remoteJid);
            var lists = GroupHistoryUtil.BuildPollAddOptionLists([pollA, pollB], [Option("A1", Group, "1@lid"), Option("B1", Group, "2@lid"), Option("X1", "999@g.us", "1@lid")]);

            Assert.That(lists.Select(list => (list.ParentMessage!.Participant, string.Join(",", list.Messages.Select(m => m.Key.Id)))), Is.EqualTo(new[] { ("1@lid", "A1"), ("2@lid", "B1") }));
        }

        [Test]
        public void PollAddOption_NeedsASharedPollCreationWhoseAuthorMatchesTheParentKey()
        {
            var poll = PollMessage("POLL", false, "1@lid");
            var plain = Text("TEXT", Now);
            var lists = GroupHistoryUtil.BuildPollAddOptionLists([poll, plain],
            [
                OptionMessage("OK", new MessageKey { Id = "POLL" }),
                OptionMessage("WRONG_AUTHOR", new MessageKey { Id = "POLL", FromMe = false, Participant = "2@lid" }),
                OptionMessage("NOT_A_POLL", new MessageKey { Id = "TEXT" }),
            ]);

            Assert.That(lists.SelectMany(list => list.Messages.Select(m => m.Key.Id)), Is.EqualTo(new[] { "OK" }));
            // an ID-only parent is written as the resolved poll's key
            Assert.That(lists[0].ParentMessage, Is.EqualTo(Key("POLL", false, "1@lid", Group)));
        }

        [Test]
        public void PollAddOption_IsDecodedInEveryBundleSection()
        {
            WebMessageInfo Record(string id) { var info = GroupHistoryUtil.ToGroupHistoryWebMessageInfo(Text(id, Now)); info.Message = new Message { PollAddOptionMessage = PollAddOption() }; return info; }
            var decoded = GroupHistoryUtil.DecodeGroupHistory(GroupHistoryUtil.EncodeGroupHistory(new GroupHistory
            {
                Messages = [Record("A")],
                CommentMessages = [Record("C")],
                OutOfWindowPinnedMessages = [Record("P")],
                ThemeMessage = Record("T"),
            }));
            foreach (var msg in new[] { decoded.Messages[0], decoded.CommentMessages![0], decoded.OutOfWindowPinnedMessages![0], decoded.ThemeMessage! })
            {
                Assert.That(msg.Message.PollAddOptionMessage.AddOption.OptionName, Is.EqualTo("Friday"));
            }
        }

        [Test]
        public void PollAddOption_LeavesOutAnOptionWhoseDisappearingTimerHasRunOut()
        {
            var poll = PollMessage("POLL", true);
            var option = OptionMessage("OPT", new MessageKey { Id = "POLL" }, t: Now - 2 * Day);
            option.EphemeralDuration = (uint)Day;
            Assert.That(GroupHistoryUtil.BuildPollAddOptionLists([poll], [option], Now), Is.Empty);
            option.ClearEphemeralDuration();
            Assert.That(GroupHistoryUtil.BuildPollAddOptionLists([poll], [option], Now), Has.Count.EqualTo(1));
        }

        [Test]
        public void PollAddOption_ResolvesAnIdOnlyPollKeyFromTheListParentOnImport()
        {
            var history = new GroupHistory
            {
                UncountedAssociatedMessageLists =
                [
                    new GroupHistoryAssociatedMessageList
                    {
                        AssociationType = 20,
                        ParentMessage = new MessageKey { RemoteJid = Group, FromMe = false, Id = "POLL", Participant = "888@lid" },
                        Messages = [OptionMessage("OPT", new MessageKey { Id = "POLL" }, option: PollAddOption(new MessageKey { Id = "POLL" }))],
                    },
                ],
            };
            var imported = Process(history);
            Assert.That(imported[0].Message.PollAddOptionMessage.PollCreationMessageKey, Is.EqualTo(Key("POLL", false, "888@lid", Group)));
        }

        [Test]
        public void Process_IgnoresListsOfOtherAssociationTypes()
        {
            var history = new GroupHistory
            {
                UncountedAssociatedMessageLists =
                [
                    new GroupHistoryAssociatedMessageList
                    {
                        Messages = [new WebMessageInfo { Key = Key("X", true), MessageTimestamp = (ulong)Now }],
                        AssociationType = (int)AssociationType.MediaAlbum,
                    },
                ],
            };
            Assert.That(Process(history), Is.Empty);
        }

        // ================================================================== 11. the group-history media type (group-history-media.test.ts)

        [Test]
        public void Media_UsesTheBareGroupHistoryHkdfInfo_AndKeepsTheWrapperForOtherTypes()
        {
            Assert.That(Encoding.UTF8.GetString(MediaMessageUtil.HkdfInfoKey("group-history")), Is.EqualTo("Group History"));
            Assert.That(Constants.MEDIA_HKDF_KEY_MAPPING["group-history"], Is.EqualTo("Group History"));
            Assert.That(Encoding.UTF8.GetString(MediaMessageUtil.HkdfInfoKey("image")), Is.EqualTo("WhatsApp Image Keys"));
            Assert.That(Encoding.UTF8.GetString(MediaMessageUtil.HkdfInfoKey("md-msg-hist")), Is.EqualTo("WhatsApp History Keys"));
        }

        [Test]
        public void Media_UploadsToTheGroupHistoryPath()
        {
            Assert.That(MediaMessageUtil.MEDIA_PATH_MAP["group-history"], Is.EqualTo("/mms/group-history"));
            Assert.That(MediaMessageUtil.ResolveUploadPath("group-history", false), Is.EqualTo("/mms/group-history"));
        }

        [Test]
        public void Media_DerivesTheKeysFromHkdfOfTheMediaKey_Golden()
        {
            var media = Golden["media"]!;
            var expanded = Hex(media["expandedHex"]);
            var keys = MediaMessageUtil.GetMediaKeys(Hex(media["mediaKeyHex"]), "group-history");
            Assert.That(keys.IV, Is.EqualTo(expanded[..16]));
            Assert.That(keys.CipherKey, Is.EqualTo(expanded[16..48]));
            Assert.That(keys.MacKey, Is.EqualTo(expanded[48..80]));
        }

        [Test]
        public async Task Media_EncryptsABundleTheWayWhatsAppExpects_Golden()
        {
            var media = Golden["media"]!;
            await using var result = await MediaMessageUtil.EncryptedStreamAsync(new MemoryStream(Hex(media["plaintextHex"])), "group-history", Hex(media["mediaKeyHex"]));
            using var encrypted = new MemoryStream();
            await result.EncWriteStream.CopyToAsync(encrypted);

            Assert.That(encrypted.ToArray(), Is.EqualTo(Hex(media["encryptedHex"])), "AES-256-CBC with a 10 byte HMAC");
            Assert.That(result.FileSha256, Is.EqualTo(Hex(media["fileSha256Hex"])));
            Assert.That(result.FileEncSha256, Is.EqualTo(Hex(media["fileEncSha256Hex"])));
        }

        // ================================================================== 12. group_history_toggle app state (group-history-toggle.test.ts)

        private sealed class ChatEvents : IDisposable
        {
            public EventEmitter Ev = new(Quiet, new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(Now)));
            public List<IReadOnlyList<ChatModel>> Updates = [];
            private readonly IDisposable tap;

            public ChatEvents() => tap = Ev.OnSync(BaileysEvents.ChatsUpdate, Updates.Add);

            public ChatModel Single => Updates.Single().Single();

            public void Dispose()
            {
                tap.Dispose();
                Ev.Dispose();
            }
        }

        private static void Sync(ChatEvents e, SyncActionValue value, string[] index, bool initialSync = false)
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.Me = new ContactModel { ID = "1@s.whatsapp.net" };
            ChatUtils.ProcessSyncAction(
                new ChatMutation { SyncAction = new SyncActionData { Value = value }, Index = index },
                e.Ev, creds, initialSync ? creds.AccountSettings : null, NullSocketStateReader.Instance, Quiet, initialSync);
        }

        private static SyncActionValue ToggleValue(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode mode)
            => new() { GroupHistoryToggleAction = new SyncActionValue.Types.GroupHistoryToggleAction { GroupHistoryToggleMode = mode } };

        private static readonly string[] ToggleIndex = ["group_history_toggle", Group];

        /// <summary>The app state patch of a chat modification (private on the socket, like in the other part tests).</summary>
        private static WAPatchCreate PatchOf(WASocket socket, ChatModification modification, string jid)
        {
            var method = typeof(ChatSocket).GetMethod("ChatModificationToAppPatch", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            return (WAPatchCreate)method.Invoke(socket, [modification, jid])!;
        }

        private static WASocket NewSocket()
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.Me = new ContactModel { ID = "27000000001:3@s.whatsapp.net", LID = "9000000001:3@lid" };
            return new WASocket(new SocketConfig
            {
                SessionName = "m8f4-" + Guid.NewGuid().ToString("N"),
                Auth = new AuthenticationState { Creds = creds, Keys = new InMemorySignalKeyStore() },
                Logger = Quiet,
                TransportFactory = () => new FakeTransport(),
            });
        }

        [Test]
        public void Toggle_BuildsTheWaWebMutation_RegularLow_IndexAndVersion1()
        {
            using var socket = NewSocket();
            var patch = PatchOf(socket, new GroupHistoryToggleChatModification { GroupHistoryToggle = true }, Group);

            Assert.That(patch.Index, Is.EqualTo(new[] { Golden["toggle"]!["index"]!.GetValue<string>(), Group }));
            Assert.That(patch.Type, Is.EqualTo("regular_low"));
            Assert.That(patch.ApiVersion, Is.EqualTo(1));
            Assert.That(patch.Operation, Is.EqualTo(SyncdMutation.Types.SyncdOperation.Set));
            Assert.That(patch.SyncAction.GroupHistoryToggleAction.GroupHistoryToggleMode, Is.EqualTo(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On));

            var off = PatchOf(socket, new GroupHistoryToggleChatModification { GroupHistoryToggle = false }, Group);
            Assert.That(off.SyncAction.GroupHistoryToggleAction.GroupHistoryToggleMode, Is.EqualTo(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.Off));
        }

        [Test]
        public void Toggle_IsSyncActionValueField97_OnTheWire_Golden()
        {
            Assert.That(ToggleValue(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On).ToByteArray(), Is.EqualTo(Hex(Golden["toggle"]!["onHex"])));
            Assert.That(ToggleValue(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.Off).ToByteArray(), Is.EqualTo(Hex(Golden["toggle"]!["offHex"])));

            var data = new SyncActionData { Index = ByteString.CopyFromUtf8("[\"group_history_toggle\",\"" + Group + "\"]"), Value = new SyncActionValue { Timestamp = 123, GroupHistoryToggleAction = new SyncActionValue.Types.GroupHistoryToggleAction { GroupHistoryToggleMode = SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.Off } }, Version = 1 };
            var decoded = SyncActionData.Parser.ParseFrom(data.ToByteArray());
            Assert.That(decoded.Value.Timestamp, Is.EqualTo(123));
            Assert.That(decoded.Value.GroupHistoryToggleAction.GroupHistoryToggleMode, Is.EqualTo(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.Off));
            Assert.That(data.ToByteArray().AsSpan().IndexOf(new byte[] { 0x8a, 0x06, 0x02, 0x08, 0x02 }), Is.GreaterThanOrEqualTo(0));
            Assert.That(SyncActionData.Parser.ParseFrom(new SyncActionData { Value = ToggleValue(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On), Version = -1 }.ToByteArray()).Version, Is.EqualTo(-1), "keeps a negative version");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Toggle_SurvivesTheWireFormat_AndIsEmittedAsChatsUpdate(bool toggle)
        {
            using var socket = NewSocket();
            var patch = PatchOf(socket, new GroupHistoryToggleChatModification { GroupHistoryToggle = toggle }, Group);
            var mutation = AppStateSyncer.RoundTrip(patch);
            Assert.That(mutation.Index, Is.EqualTo(ToggleIndex));

            using var e = new ChatEvents();
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.Me = new ContactModel { ID = "1@s.whatsapp.net" };
            ChatUtils.ProcessSyncAction(mutation, e.Ev, creds, null, NullSocketStateReader.Instance, Quiet);
            Assert.That(e.Single.ID, Is.EqualTo(Group));
            Assert.That(e.Single.GroupHistoryToggle, Is.EqualTo(toggle));
            Assert.That(e.Single is ChatUpdate { Conditional: null }, Is.True, "outside the initial sync nothing waits");
        }

        [Test]
        public void Toggle_WaitsForTheChatDuringTheInitialSync()
        {
            using var e = new ChatEvents();
            Sync(e, ToggleValue(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On), ToggleIndex, initialSync: true);

            var update = (ChatUpdate)e.Single;
            Assert.That(update.Conditional, Is.Not.Null);
            var view = new FakeBufferView();
            Assert.That(update.Conditional!(view), Is.Null, "the chat is not known yet");
            view.Chats.Add(Group);
            Assert.That(update.Conditional(view), Is.True);
        }

        // ------------------------------------------------------------------ the initial sync flag of processSyncAction (chat-utils.ts isInitialSync)

        private sealed class OneChatReader : ISocketStateReader
        {
            public ChatModel Chat = new() { ID = "27111111111@s.whatsapp.net", UnreadCount = 5 };
            public ChatModel? GetChat(string? jid) => jid == Chat.ID ? Chat : null;
            public ContactModel? GetContact(string jid) => jid == Chat.ID ? new ContactModel { ID = jid } : null;
            public MessageModel? GetMessage(string id) => null;
            public GroupMetadataModel? GetGroup(string jid) => null;
        }

        private static void Process(ChatEvents e, SyncActionValue value, string[] index, bool initialSync, AccountSettings? settings, ISocketStateReader reader)
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.Me = new ContactModel { ID = "1@s.whatsapp.net" };
            ChatUtils.ProcessSyncAction(new ChatMutation { SyncAction = new SyncActionData { Value = value }, Index = index }, e.Ev, creds, settings, reader, Quiet, initialSync);
        }

        [Test]
        public void InitialSync_TheFlagIsExplicit_NotInferredFromTheAccountSettings()
        {
            var read = new SyncActionValue { MarkChatAsReadAction = new SyncActionValue.Types.MarkChatAsReadAction { Read = false } };
            var unread = new SyncActionValue { MarkChatAsReadAction = new SyncActionValue.Types.MarkChatAsReadAction { Read = true } };
            var index = new[] { "markChatAsRead", "27111111111@s.whatsapp.net" };

            // marking a chat read leaves it read; during the initial sync that is a null update, which here is 0 either way, so check unread
            var reader = new OneChatReader();
            using var e = new ChatEvents();
            Process(e, unread, index, initialSync: true, settings: null, reader);
            Assert.That(reader.Chat.UnreadCount, Is.EqualTo(0));
            reader.Chat.UnreadCount = 5;
            Process(e, read, index, initialSync: true, settings: null, reader);
            Assert.That(reader.Chat.UnreadCount, Is.EqualTo(-1));
        }

        [Test]
        public void InitialSync_ADeleteChatIsOnlyEmittedOutsideTheInitialSync()
        {
            var deletes = new List<ChatModel>();
            using var e = new ChatEvents();
            using var tap = e.Ev.OnSync(BaileysEvents.ChatsDelete, ids => deletes.AddRange(ids.Select(i => new ChatModel { ID = i })));
            var delete = new SyncActionValue { DeleteChatAction = new SyncActionValue.Types.DeleteChatAction() };
            var index = new[] { "deleteChat", "27111111111@s.whatsapp.net" };

            Process(e, delete, index, initialSync: true, settings: AuthenticationUtils.InitAuthCreds().AccountSettings, new OneChatReader());
            Process(e, delete, index, initialSync: true, settings: null, new OneChatReader());
            e.Ev.WaitForIdleAsync().GetAwaiter().GetResult();
            Assert.That(deletes, Is.Empty, "never during the initial sync, with or without account settings");

            Process(e, delete, index, initialSync: false, settings: null, new OneChatReader());
            e.Ev.WaitForIdleAsync().GetAwaiter().GetResult();
            Assert.That(deletes, Has.Count.EqualTo(1));
        }

        [Test]
        public void InitialSync_TheToggleWaitsOnTheFlag_EvenWithoutAccountSettings()
        {
            using var e = new ChatEvents();
            var on = ToggleValue(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On);
            Process(e, on, ToggleIndex, initialSync: true, settings: null, NullSocketStateReader.Instance);
            Assert.That(((ChatUpdate)e.Updates.Single().Single()).Conditional, Is.Not.Null);

            using var settled = new ChatEvents();
            Process(settled, on, ToggleIndex, initialSync: false, settings: AuthenticationUtils.InitAuthCreds().AccountSettings, NullSocketStateReader.Instance);
            Assert.That(((ChatUpdate)settled.Updates.Single().Single()).Conditional, Is.Null, "settings alone do not make it an initial sync");
        }

        private sealed class FakeBufferView : IBufferedEventView
        {
            public HashSet<string> Chats { get; } = new();
            public bool HasMessageUpsert(MessageKey key) => false;
            public bool HasHistoryMessage(MessageKey key) => false;
            public bool HasChatUpsert(string chatId) => Chats.Contains(chatId);
            public bool HasHistoryChat(string chatId) => false;
            public bool HasHistorySet => false;
        }

        [Test]
        public void Toggle_IgnoresAMutationWithoutAnOnOrOffMode_OrNotOnAGroup()
        {
            using var e = new ChatEvents();
            Sync(e, new SyncActionValue(), ToggleIndex);
            Sync(e, ToggleValue(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.Unknown), ToggleIndex);
            Sync(e, ToggleValue(SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On), ["group_history_toggle", "1@s.whatsapp.net"]);
            Assert.That(e.Updates, Is.Empty);
        }

        [Test]
        public void Toggle_IsMergedIntoTheChat_AndFalseIsNotLost()
        {
            var chat = new ChatModel { ID = Group, Name = "G", GroupHistoryToggle = true };
            BaileysCSharp.Core.Store.LiteDbStore.ApplyChatUpdate(chat, new ChatUpdate { ID = Group, GroupHistoryToggle = false });
            Assert.That(chat.GroupHistoryToggle, Is.False);
            BaileysCSharp.Core.Store.LiteDbStore.ApplyChatUpdate(chat, new ChatModel { ID = Group });
            Assert.That(chat.GroupHistoryToggle, Is.False, "an update that does not carry it leaves it");
            Assert.That(chat.Name, Is.EqualTo("G"));
        }

        // ================================================================== 13. member share history mode (groups-share-history.test.ts)

        [Test]
        public void GroupCreate_SendsMemberShareGroupHistoryMode_OnlyWhenAsked()
        {
            var withMode = GroupSocket.BuildGroupCreateNode("G", "KEY", ["2@s.whatsapp.net"], new GroupCreateOptions { MemberShareGroupHistoryMode = MemberShareHistoryMode.AllMemberShare });
            Assert.That(withMode.tag, Is.EqualTo("create"));
            Assert.That(withMode.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["subject"] = "G", ["key"] = "KEY" }));
            var children = (BinaryNode[])withMode.content;
            Assert.That(children.Where(c => c.tag == "participant").Select(c => c.getattr("jid")), Is.EqualTo(new[] { "2@s.whatsapp.net" }));
            Assert.That(children.Single(c => c.tag == "member_share_group_history_mode").content, Is.EqualTo("all_member_share"));

            var admin = GroupSocket.BuildGroupCreateNode("G", "KEY", ["2@s.whatsapp.net"], new GroupCreateOptions { MemberShareGroupHistoryMode = MemberShareHistoryMode.AdminShare });
            Assert.That(((BinaryNode[])admin.content).Single(c => c.tag == "member_share_group_history_mode").content, Is.EqualTo("admin_share"));

            var plain = GroupSocket.BuildGroupCreateNode("G", "KEY", ["2@s.whatsapp.net"]);
            Assert.That(((BinaryNode[])plain.content).Any(c => c.tag == "member_share_group_history_mode"), Is.False);
        }

        [Test]
        public void GroupMetadata_ReadsTheMemberShareGroupHistoryMode()
        {
            BinaryNode Result(params BinaryNode[] children) => new("iq") { attrs = { ["type"] = "result" }, content = new[] { new BinaryNode("group") { attrs = { ["id"] = "120363000000000000", ["creation"] = "1700000000", ["s_t"] = "1700000000", ["subject"] = "G" }, content = children } } };

            var meta = GroupUtils.ExtractGroupMetadata(Result(new BinaryNode("member_share_group_history_mode", Encoding.UTF8.GetBytes("all_member_share"))));
            Assert.That(meta.MemberShareGroupHistoryMode, Is.EqualTo("all_member_share"));
            Assert.That(meta.ID, Is.EqualTo(Group));
            Assert.That(GroupUtils.ExtractGroupMetadata(Result()).MemberShareGroupHistoryMode, Is.Null);
            Assert.That(GroupUtils.ExtractGroupMetadata(Result(new BinaryNode("member_share_group_history_mode", Encoding.UTF8.GetBytes("all_member_share_toggle_on")))).MemberShareGroupHistoryMode, Is.EqualTo(GroupMemberShareHistoryModes.AllMemberShareToggleOn));
        }

        [Test]
        public void GroupUpdateProperty_UsesTheQueryIdWaWebPersists()
        {
            Assert.That(QueryIds.GROUP_UPDATE_PROPERTY, Is.EqualTo(Golden["mex"]!["groupUpdatePropertyQueryId"]!.GetValue<string>()));
            Assert.That(XWAPaths.xwa2_group_update_property, Is.EqualTo("xwa2_group_update_property"));
        }

        [TestCase(MemberShareHistoryMode.AllMemberShare, "variablesAll")]
        [TestCase(MemberShareHistoryMode.AdminShare, "variablesAdmin")]
        public async Task GroupMemberShareHistoryMode_SendsTheGroupPropertyMutation(MemberShareHistoryMode mode, string golden)
        {
            using var rig = await M8PartF4SocketTests.Rig.ConnectedAsync();
            var call = rig.Socket.GroupMemberShareHistoryMode(Group, mode);
            var iq = rig.Server.WaitFor(n => n.tag == "iq" && n.getattr("xmlns") == "w:mex", "the mex query");
            var query = ((BinaryNode[])iq.content).Single(c => c.tag == "query");

            Assert.That(iq.attrs, Does.ContainKey("type").WithValue("get"));
            Assert.That(iq.getattr("to"), Is.EqualTo("@s.whatsapp.net"));
            Assert.That(query.getattr("query_id"), Is.EqualTo(QueryIds.GROUP_UPDATE_PROPERTY));
            Assert.That(Encoding.UTF8.GetString((byte[])query.content), Is.EqualTo(Golden["mex"]![golden]!.GetValue<string>()));

            rig.Respond(iq, Encoding.UTF8.GetBytes("{\"data\":{\"xwa2_group_update_property\":{\"id\":\"" + Group + "\",\"state\":\"ACTIVE\"}}}"));
            await call.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Test]
        public async Task GroupMemberShareHistoryMode_FailsWhenTheGroupIsNotActive()
        {
            using var rig = await M8PartF4SocketTests.Rig.ConnectedAsync();
            var call = rig.Socket.GroupMemberShareHistoryMode(Group, MemberShareHistoryMode.AdminShare);
            var iq = rig.Server.WaitFor(n => n.tag == "iq" && n.getattr("xmlns") == "w:mex", "the mex query");
            rig.Respond(iq, Encoding.UTF8.GetBytes("{\"data\":{\"xwa2_group_update_property\":{\"id\":\"" + Group + "\",\"state\":\"SUSPENDED\"}}}"));

            var ex = Assert.ThrowsAsync<Boom>(() => call.WaitAsync(TimeSpan.FromSeconds(10)))!;
            Assert.That(ex.Message, Does.Contain("SUSPENDED"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(405));
        }

        // ------------------------------------------------------------------ the MEX notification (messages-recv.group-share-history.test.ts)

        private sealed class MexRig : IDisposable
        {
            public EventEmitter Ev = new(Quiet, new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(Now)));
            public List<IReadOnlyList<GroupMetadataModel>> Updates = [];
            public MexNotificationHandler Handler;
            private readonly IDisposable tap;

            public MexRig(Func<string, bool>? ignore = null)
            {
                tap = Ev.OnSync(BaileysEvents.GroupsUpdate, Updates.Add);
                Handler = new MexNotificationHandler(Ev, Quiet, new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(Now)), _ => Task.CompletedTask, ignore);
            }

            public static BinaryNode Notification(string json) => new("notification")
            {
                attrs = { ["from"] = "s.whatsapp.net", ["type"] = "mex", ["id"] = "n1", ["t"] = "1700000000" },
                content = new[] { new BinaryNode("update") { attrs = { ["op_name"] = "NotificationGroupMemberShareGroupHistoryModePropertyUpdate" }, content = Encoding.UTF8.GetBytes(json) } },
            };

            public Task Notify(string id, string mode, string? updatedBy = null)
                => Handler.HandleAsync(Notification("{\"data\":{\"xwa2_notify_group_on_prop_change\":{\"id\":\"" + id + "\",\"update_time\":\"1700000000000\",\"properties\":{\"member_share_group_history_mode\":\"" + mode + "\"}"
                    + (updatedBy != null ? ",\"updated_by\":" + updatedBy : "") + "}}}"));

            public void Dispose()
            {
                tap.Dispose();
                Ev.Dispose();
            }
        }

        [Test]
        public async Task MexNotification_EmitsGroupsUpdate_WithTheNewModeAndAuthor()
        {
            using var rig = new MexRig();
            await rig.Notify(Group, "ALL_MEMBER_SHARE", "{\"id\":\"99999@lid\",\"pn\":\"5511999999999@s.whatsapp.net\",\"notify_name\":\"A\"}");

            var update = rig.Updates.Single().Single();
            Assert.That(update.ID, Is.EqualTo(Group));
            Assert.That(update.MemberShareGroupHistoryMode, Is.EqualTo("all_member_share"));
            Assert.That(update.Author, Is.EqualTo("99999@lid"));
            Assert.That(update.AuthorPn, Is.EqualTo("5511999999999@s.whatsapp.net"));
        }

        [Test]
        public async Task MexNotification_IgnoresAnIdThatIsNotAGroup_AndDropsNonStringUpdaterFields()
        {
            using var rig = new MexRig();
            await rig.Notify("not-a-jid", "ADMIN_SHARE", "{\"id\":\"99999@lid\"}");
            await rig.Notify(Group, "ADMIN_SHARE", "{\"id\":42,\"pn\":{\"x\":1}}");

            var update = rig.Updates.Single().Single();
            Assert.That(update.ID, Is.EqualTo(Group));
            Assert.That(update.MemberShareGroupHistoryMode, Is.EqualTo("admin_share"));
            Assert.That(update.Author, Is.Null);
            Assert.That(update.AuthorPn, Is.Null);
        }

        [Test]
        public async Task MexNotification_AnyOtherModeIsAdminShare_AndAGroupTheAppIgnoresIsSkipped()
        {
            using var rig = new MexRig(jid => jid == "120363000000000001@g.us");
            await rig.Notify("120363000000000001@g.us", "ADMIN_SHARE");
            await rig.Notify("120363000000000002@g.us", "SOMETHING_NEW");

            var update = rig.Updates.Single().Single();
            Assert.That(update.ID, Is.EqualTo("120363000000000002@g.us"));
            Assert.That(update.MemberShareGroupHistoryMode, Is.EqualTo("admin_share"));
        }

        [Test]
        public async Task MexNotification_WithoutAPayloadEmitsNothing()
        {
            using var rig = new MexRig();
            await rig.Handler.HandleAsync(MexRig.Notification("{\"data\":{\"xwa2_notify_group_on_prop_change\":{\"id\":\"" + Group + "\"}}}"));
            await rig.Handler.HandleAsync(MexRig.Notification("{\"data\":{}}"));
            Assert.That(rig.Updates, Is.Empty);
        }

        // ================================================================== 14. registration payload (validate-connection.test.ts and the DeviceProps of upstream)

        private static DeviceProps PropsOf(ClientPayload payload) => DeviceProps.Parser.ParseFrom(payload.DevicePairingData.DeviceProps);

        [Test]
        public void Registration_AdvertisesGroupHistorySupport_AsWaWebDoes()
        {
            var payload = ValidateConnectionUtil.GenerateRegistrationNode(AuthenticationUtils.InitAuthCreds(), new SocketConfig());
            var props = PropsOf(payload);
            Assert.That(props.HistorySyncConfig.SupportGroupHistory, Is.True);
            Assert.That(props.HistorySyncConfig.SupportMessageAssociation, Is.True);
        }

        [Test]
        public void Registration_HistorySyncConfig_MatchesTheUpstreamLiteral()
        {
            var config = Golden["deviceProps"]!["historySyncConfig"]!.AsObject();
            var sync = PropsOf(ValidateConnectionUtil.GenerateRegistrationNode(AuthenticationUtils.InitAuthCreds(), new SocketConfig())).HistorySyncConfig;
            var actual = DeviceProps.Types.HistorySyncConfig.Descriptor.Fields.InFieldNumberOrder().Where(f => !f.IsRepeated && f.Accessor.HasValue(sync)).ToDictionary(f => f.JsonName, f => f.Accessor.GetValue(sync)!.ToString()!.ToLowerInvariant());
            var expected = config.Where(p => p.Value!.GetValue<string>() != "undefined").ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
            Assert.That(actual, Is.EquivalentTo(expected));
        }

        private static IEnumerable<int> DeviceCases() => Enumerable.Range(0, Golden["deviceProps"]!["cases"]!.AsArray().Count);

        [TestCaseSource(nameof(DeviceCases))]
        public void Registration_DeviceProps_AreByteIdenticalToUpstream(int index)
        {
            var c = Golden["deviceProps"]!["cases"]![index]!;
            var config = new SocketConfig { Browser = [c["os"]!.GetValue<string>(), c["browser"]!.GetValue<string>(), "1.0"], SyncFullHistory = c["requireFullSync"]!.GetValue<bool>() };
            var payload = ValidateConnectionUtil.GenerateRegistrationNode(AuthenticationUtils.InitAuthCreds(), config);

            Assert.That(payload.DevicePairingData.DeviceProps.ToByteArray(), Is.EqualTo(Hex(c["hex"])), c["browser"]!.GetValue<string>());
            Assert.That(Golden["deviceProps"]!["version"]!.AsArray().Select(v => v!.GetValue<int>()), Is.EqualTo(new[] { 10, 15, 7 }));
        }

        [Test]
        public void Registration_ClientPayload_MatchesUpstream()
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            var config = new SocketConfig { Browser = ["Mac OS", "Chrome", "10.15.7"], PushName = "Tester" };
            var payload = ValidateConnectionUtil.GenerateRegistrationNode(creds, config);

            Assert.That(payload.HasPassive && !payload.Passive, Is.True, "passive: false is sent");
            Assert.That(payload.HasPull && !payload.Pull, Is.True, "pull: false is sent");
            Assert.That(payload.HasLidDbMigrated, Is.False);
            Assert.That(payload.ConnectType, Is.EqualTo(ClientPayload.Types.ConnectType.WifiUnknown));
            Assert.That(payload.ConnectReason, Is.EqualTo(ClientPayload.Types.ConnectReason.UserActivated));
            Assert.That(payload.PushName, Is.EqualTo("Tester"));
            Assert.That(payload.WebInfo.WebSubPlatform, Is.EqualTo(ClientPayload.Types.WebInfo.Types.WebSubPlatform.WebBrowser));

            var agent = payload.UserAgent;
            var expected = Golden["userAgent"]!;
            Assert.That(agent.Platform, Is.EqualTo(ClientPayload.Types.UserAgent.Types.Platform.Web));
            Assert.That(agent.ReleaseChannel, Is.EqualTo(ClientPayload.Types.UserAgent.Types.ReleaseChannel.Release));
            Assert.That(agent.Device, Is.EqualTo(expected["device"]!.GetValue<string>()));
            Assert.That(agent.OsVersion, Is.EqualTo(expected["osVersion"]!.GetValue<string>()));
            Assert.That(agent.OsBuildNumber, Is.EqualTo(expected["osBuildNumber"]!.GetValue<string>()));
            Assert.That(agent.Mnc, Is.EqualTo(expected["mnc"]!.GetValue<string>()));
            Assert.That(agent.Mcc, Is.EqualTo(expected["mcc"]!.GetValue<string>()));
            Assert.That(agent.LocaleLanguageIso6391, Is.EqualTo("en"));
            Assert.That(agent.HasManufacturer, Is.False, "upstream sends no manufacturer");
            Assert.That(payload.DevicePairingData.BuildHash.ToByteArray(), Is.EqualTo(MD5.HashData(Encoding.UTF8.GetBytes(string.Join(".", config.Version)))));
            Assert.That(payload.DevicePairingData.ESkeyId.ToByteArray(), Has.Length.EqualTo(3));
        }

        [Test]
        public void Login_ClientPayload_MatchesUpstream()
        {
            var payload = ValidateConnectionUtil.GenerateLoginNode("27000000001:3@s.whatsapp.net", new SocketConfig { PushName = "Tester" });

            Assert.That(payload.Passive, Is.True);
            Assert.That(payload.Pull, Is.True);
            Assert.That(payload.HasLidDbMigrated && !payload.LidDbMigrated, Is.True, "lidDbMigrated: false is sent");
            Assert.That(payload.Username, Is.EqualTo(27000000001ul));
            Assert.That(payload.Device, Is.EqualTo(3u));
            Assert.That(payload.PushName, Is.EqualTo("Tester"));
            Assert.That(payload.DevicePairingData, Is.Null);
            Assert.That(payload.UserAgent.Device, Is.EqualTo("Desktop"));
        }

        [Test]
        public void ClientPayload_APushNameIsOnlySentWhenSet()
        {
            Assert.That(ValidateConnectionUtil.GetClientPayload(new SocketConfig()).HasPushName, Is.False);
            Assert.That(ValidateConnectionUtil.GetClientPayload(new SocketConfig { PushName = "" }).HasPushName, Is.False);
        }

        [Test]
        public void ClientPayload_AnAndroidBrowserIsAnAndroidAgentWithoutWebInfo()
        {
            var payload = ValidateConnectionUtil.GetClientPayload(new SocketConfig { Browser = ["Baileys", "Android", "1"] });
            Assert.That(payload.UserAgent.Platform, Is.EqualTo(ClientPayload.Types.UserAgent.Types.Platform.Android));
            Assert.That(payload.WebInfo, Is.Null);
            Assert.That(PropsOf(ValidateConnectionUtil.GenerateRegistrationNode(AuthenticationUtils.InitAuthCreds(), new SocketConfig { Browser = ["Baileys", "Android", "1"] })).PlatformType, Is.EqualTo(DeviceProps.Types.PlatformType.AndroidPhone));
        }

        [TestCase("Chrome", DeviceProps.Types.PlatformType.Chrome)]
        [TestCase("chrome", DeviceProps.Types.PlatformType.Chrome)]
        [TestCase("Firefox", DeviceProps.Types.PlatformType.Firefox)]
        [TestCase("Edge", DeviceProps.Types.PlatformType.Edge)]
        [TestCase("Desktop", DeviceProps.Types.PlatformType.Desktop)]
        [TestCase("ipad", DeviceProps.Types.PlatformType.Ipad)]
        [TestCase("android", DeviceProps.Types.PlatformType.AndroidPhone)]
        [TestCase("ANDROID_TABLET", DeviceProps.Types.PlatformType.AndroidTablet)]
        [TestCase("Netscape", DeviceProps.Types.PlatformType.Chrome)]
        public void PlatformType_IsLookedUpByName_AndDefaultsToChrome(string name, DeviceProps.Types.PlatformType expected)
            => Assert.That(ValidateConnectionUtil.GetPlatformType(name), Is.EqualTo(expected));
    }
}
