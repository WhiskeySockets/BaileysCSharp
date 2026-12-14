using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Proto;
using System.IO.Compression;
using System.Security.Cryptography;
using static BaileysCSharp.Core.Utils.JidUtils;
using static BaileysCSharp.Core.Utils.MessageUtil;
using AssociationType = Proto.MessageAssociation.Types.AssociationType;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>One <c>UncountedAssociatedMessageList</c> of a bundle (WAWebProtobufsGroupHistory.pb).</summary>
    public sealed class GroupHistoryAssociatedMessageList
    {
        public List<WebMessageInfo> Messages { get; set; } = new();
        public MessageKey? ParentMessage { get; set; }

        /// <summary>The raw association type, kept as a number so a value newer than the enum survives a round trip.</summary>
        public int? AssociationType { get; set; }
    }

    /// <summary>
    /// The plaintext of a group history bundle, <c>GroupHistory</c> in WAWebProtobufsGroupHistory.pb. The proto file of this library does not
    /// carry this message, so it is coded by hand in <see cref="GroupHistoryUtil"/>.
    /// </summary>
    public sealed class GroupHistory
    {
        /// <summary>Messages in the time window, newest first.</summary>
        public List<WebMessageInfo> Messages { get; set; } = new();
        public List<GroupHistoryAssociatedMessageList>? UncountedAssociatedMessageLists { get; set; }
        public List<WebMessageInfo>? CommentMessages { get; set; }

        /// <summary>Pinned messages older than the window.</summary>
        public List<WebMessageInfo>? OutOfWindowPinnedMessages { get; set; }
        public WebMessageInfo? ThemeMessage { get; set; }
    }

    /// <summary>One entry of a bundle's <c>&lt;reporting&gt;</c> node.</summary>
    public sealed record GroupHistoryReportingToken(string StanzaId, byte[]? ReportingToken = null, int? Version = null);

    /// <summary>Options of <see cref="GroupHistoryUtil.SelectGroupHistoryMessages"/>.</summary>
    public sealed class SelectGroupHistoryOptions
    {
        /// <summary>Unix seconds, defaults to now.</summary>
        public long? Now { get; set; }

        /// <summary>Defaults to 100.</summary>
        public long? Limit { get; set; }

        /// <summary>Defaults to 30 days.</summary>
        public long? TimeLimitSeconds { get; set; }
    }

    /// <summary>
    /// Baileys <c>Utils/group-history.ts</c>: group message history ("Send message history" of WhatsApp). A bundle is a zlib compressed
    /// <c>GroupHistory</c> message, encrypted and uploaded as <c>group-history</c> media; the <c>MessageHistoryBundle</c> message that points at it goes
    /// to the new members with pairwise sessions only.
    /// </summary>
    public static class GroupHistoryUtil
    {
        /// <summary>Mimetype of the encrypted bundle (WAWebMessageHistoryValidation).</summary>
        public const string GroupHistoryMimetype = "application/protobuf";

        /// <summary>ABProp group_history_message_count_limit.</summary>
        public const int GroupHistoryMessageCountLimit = 100;

        /// <summary>ABProp group_history_messages_time_limit_secs: senders only share the last 30 days.</summary>
        public const long GroupHistoryTimeLimitSeconds = 30 * 24 * 60 * 60;

        /// <summary>ABProp group_history_messages_time_limit_receiver_enforcement_secs (45 days); receivers drop <c>t + 2 * limit &lt; now</c>.</summary>
        public const long GroupHistoryReceiverTimeLimitSeconds = 45 * 24 * 60 * 60;

        /// <summary>ABProp group_history_bundle_time_limit_receiver_enforcement_secs: a bundle is only imported within 14 days.</summary>
        public const long GroupHistoryBundleTimeLimitSeconds = 14 * 24 * 60 * 60;

        /// <summary>
        /// Largest bundle a receiver downloads (after decryption). WA Web sets no explicit cap; a bundle holds at most 100 messages plus pins and
        /// comments, so this leaves ample room while bounding memory.
        /// </summary>
        public const int GroupHistoryMaxDownloadBytes = 16 * 1024 * 1024;

        /// <summary>
        /// Most records (messages, lists, list entries, comments, pins, theme) a receiver decodes from one bundle. A sender bundles at most 100
        /// messages and one pin; this leaves room for comments and poll options.
        /// </summary>
        public const int GroupHistoryMaxRecords = 5_000;

        /// <summary>Largest inflated bundle a receiver decodes, so a small zlib payload cannot expand without bound.</summary>
        public const int GroupHistoryMaxInflatedBytes = 64 * 1024 * 1024;

        /// <summary>ABProp pinned_messages_m2_pin_max: how many current pins WA Web looks at.</summary>
        public const int GroupHistoryPinLimit = 1;

        /// <summary>Version of the reporting tokens Baileys generates (ABProp rt_sender_reporting_token_version).</summary>
        private const int GroupHistoryReportingTokenVersion = 2;

        /// <summary><c>MessageAssociation.AssociationType.POLL_ADD_OPTION</c>.</summary>
        private const int PollAddOptionAssociation = (int)AssociationType.PollAddOption;

        // ------------------------------------------------------------------------------------------------ wire format

        private static byte[] SerializeMessage(WebMessageInfo message) => message.ToByteArray();

        private static void WriteField(CodedOutputStream output, int field, byte[] bytes)
        {
            output.WriteTag(field, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(bytes));
        }

        private static byte[] ToBytes(Action<CodedOutputStream> write)
        {
            using var stream = new MemoryStream();
            using (var output = new CodedOutputStream(stream, true))
            {
                write(output);
                output.Flush();
            }

            return stream.ToArray();
        }

        /// <summary>Encodes a <c>GroupHistory</c> message (before compression).</summary>
        public static byte[] EncodeGroupHistory(GroupHistory history)
            => ToBytes(output =>
            {
                foreach (var msg in history.Messages)
                {
                    WriteField(output, 1, SerializeMessage(msg));
                }

                foreach (var list in history.UncountedAssociatedMessageLists ?? [])
                {
                    var inner = ToBytes(innerOutput =>
                    {
                        foreach (var msg in list.Messages)
                        {
                            WriteField(innerOutput, 1, SerializeMessage(msg));
                        }

                        if (list.ParentMessage != null)
                        {
                            WriteField(innerOutput, 2, list.ParentMessage.ToByteArray());
                        }

                        if (list.AssociationType is { } association)
                        {
                            innerOutput.WriteTag(3, WireFormat.WireType.Varint);
                            innerOutput.WriteInt32(association);
                        }
                    });
                    WriteField(output, 2, inner);
                }

                foreach (var msg in history.CommentMessages ?? [])
                {
                    WriteField(output, 3, SerializeMessage(msg));
                }

                foreach (var msg in history.OutOfWindowPinnedMessages ?? [])
                {
                    WriteField(output, 4, SerializeMessage(msg));
                }

                if (history.ThemeMessage != null)
                {
                    WriteField(output, 5, SerializeMessage(history.ThemeMessage));
                }
            });

        /// <summary>Decodes a <c>GroupHistory</c> message (after decompression); unknown fields are skipped.</summary>
        public static GroupHistory DecodeGroupHistory(byte[] bytes)
        {
            var history = new GroupHistory();
            var records = 0;
            void CountRecord()
            {
                if (++records > GroupHistoryMaxRecords)
                {
                    throw new Boom("group history bundle has too many records", new BoomData(413));
                }
            }

            var input = new CodedInputStream(bytes);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                var field = WireFormat.GetTagFieldNumber(tag);
                if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                {
                    input.SkipLastField();
                    continue;
                }

                var value = input.ReadBytes().ToByteArray();
                if (field >= 1 && field <= 5)
                {
                    CountRecord();
                }

                switch (field)
                {
                    case 1:
                        history.Messages.Add(WebMessageInfo.Parser.ParseFrom(value));
                        break;
                    case 2:
                        {
                            var list = new GroupHistoryAssociatedMessageList();
                            var inner = new CodedInputStream(value);
                            uint innerTag;
                            while ((innerTag = inner.ReadTag()) != 0)
                            {
                                var innerField = WireFormat.GetTagFieldNumber(innerTag);
                                var wireType = WireFormat.GetTagWireType(innerTag);
                                if (innerField == 1 && wireType == WireFormat.WireType.LengthDelimited)
                                {
                                    CountRecord();
                                    list.Messages.Add(WebMessageInfo.Parser.ParseFrom(inner.ReadBytes()));
                                }
                                else if (innerField == 2 && wireType == WireFormat.WireType.LengthDelimited)
                                {
                                    list.ParentMessage = MessageKey.Parser.ParseFrom(inner.ReadBytes());
                                }
                                else if (innerField == 3 && wireType == WireFormat.WireType.Varint)
                                {
                                    list.AssociationType = inner.ReadInt32();
                                }
                                else
                                {
                                    inner.SkipLastField();
                                }
                            }

                            (history.UncountedAssociatedMessageLists ??= []).Add(list);
                            break;
                        }

                    case 3:
                        (history.CommentMessages ??= []).Add(WebMessageInfo.Parser.ParseFrom(value));
                        break;
                    case 4:
                        (history.OutOfWindowPinnedMessages ??= []).Add(WebMessageInfo.Parser.ParseFrom(value));
                        break;
                    case 5:
                        history.ThemeMessage = WebMessageInfo.Parser.ParseFrom(value);
                        break;
                }
            }

            return history;
        }

        /// <summary>zlib (RFC 1950), as WA Web's <c>fflate.zlibSync</c> (WAWebSerializeGroupHistoryMessages).</summary>
        public static byte[] CompressGroupHistory(byte[] bytes)
        {
            using var output = new MemoryStream();
            using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, true))
            {
                zlib.Write(bytes, 0, bytes.Length);
            }

            return output.ToArray();
        }

        /// <summary>Inflates a bundle; a payload that expands past <paramref name="maxOutputLength"/> is a <see cref="Boom"/> 413, invalid zlib data a 400.</summary>
        public static byte[] DecompressGroupHistory(byte[] bytes, int maxOutputLength = GroupHistoryMaxInflatedBytes)
        {
            using var input = new MemoryStream(bytes);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            try
            {
                int read;
                while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > maxOutputLength)
                    {
                        throw new Boom("group history bundle inflates beyond the size limit", new BoomData(413));
                    }

                    output.Write(buffer, 0, read);
                }
            }
            catch (InvalidDataException ex)
            {
                throw new Boom("invalid group history bundle compression: " + ex.Message, new BoomData(400));
            }

            return output.ToArray();
        }

        // ------------------------------------------------------------------------------------------------ message selection

        private static long ToNumber(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

        private static long Timestamp(WebMessageInfo msg) => msg.HasMessageTimestamp ? ToNumber(msg.MessageTimestamp) : 0;

        /// <summary>
        /// Whether a disappearing message has expired by <paramref name="now"/>. The timer comes from the message info (<c>ephemeralDuration</c>,
        /// <c>ephemeralStartTimestamp</c>) or, for messages generated locally, from the content's <c>contextInfo.expiration</c> counted from the
        /// message timestamp.
        /// </summary>
        public static bool IsExpiredDisappearingMessage(WebMessageInfo msg, long now)
        {
            // an undone keep (UNDO_KEEP_FOR_ALL) expires normally
            if (msg.KeepInChat is { HasKeepType: true } keep && keep.KeepType == KeepType.KeepForAll)
            {
                return false;
            }

            long duration = msg.HasEphemeralDuration && msg.EphemeralDuration > 0 ? msg.EphemeralDuration : MessageSecretStore.GetEphemeralExpiration(msg.Message);
            var start = msg.HasEphemeralStartTimestamp && msg.EphemeralStartTimestamp > 0 ? ToNumber(msg.EphemeralStartTimestamp) : Timestamp(msg);
            return duration > 0 && start > 0 && start + duration <= now;
        }

        /// <summary>Whether the message is view-once media, looking through ephemeral and other future-proof wrappers.</summary>
        private static bool IsViewOnceContent(Message? message)
        {
            if (message == null) return false;
            if (message.ViewOnceMessage != null || message.ViewOnceMessageV2 != null || message.ViewOnceMessageV2Extension != null) return true;
            var inner = message.EphemeralMessage?.Message
                ?? message.DocumentWithCaptionMessage?.Message
                ?? message.EditedMessage?.Message
                ?? message.DeviceSentMessage?.Message;
            if (inner != null && IsViewOnceContent(inner)) return true;
            var content = NormalizeMessageContent(message);
            return content?.ImageMessage?.ViewOnce == true || content?.VideoMessage?.ViewOnce == true || content?.AudioMessage?.ViewOnce == true;
        }

        /// <summary>
        /// Whether a message type can go into a bundle. Mirrors WAWebGroupHistorySupportedMessageTypesUtil: chat, image, audio, ptt, ptv, video,
        /// vcard, location, document, multi_vcard, revoked, sticker, groups_v4_invite, poll creation, poll update, event creation, event response
        /// and album.
        /// </summary>
        public static bool IsGroupHistoryShareableMessage(WebMessageInfo msg)
        {
            if (msg.HasMessageStubType && msg.MessageStubType == WebMessageInfo.Types.StubType.Revoke)
            {
                return true;
            }

            // group statuses expire after 24 hours and are not chat history; normalizing would expose their content
            if (GroupStatusUtil.IsGroupStatusMessage(msg))
            {
                return false;
            }

            // view-once media was addressed to the original members only
            if (IsViewOnceContent(msg.Message))
            {
                return false;
            }

            var content = NormalizeMessageContent(msg.Message);
            if (content == null)
            {
                return false;
            }

            return !string.IsNullOrEmpty(content.Conversation)
                || content.ExtendedTextMessage != null
                || content.ImageMessage != null
                || content.AudioMessage != null
                || content.PtvMessage != null
                || content.VideoMessage != null
                || content.ContactMessage != null
                || content.ContactsArrayMessage != null
                || content.LocationMessage != null
                || content.DocumentMessage != null
                || content.StickerMessage != null
                || content.GroupInviteMessage != null
                || content.PollCreationMessage != null
                || content.PollCreationMessageV2 != null
                || content.PollCreationMessageV3 != null
                || content.PollCreationMessageV5 != null
                || content.PollCreationMessageV6 != null
                || content.PollUpdateMessage != null
                || content.EventMessage != null
                || content.EncEventResponseMessage != null
                || content.AlbumMessage != null;
        }

        private static long NowSeconds() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        /// <summary>
        /// Picks the messages WA Web would put in a bundle (WAWebRetrieveMessagesForBundle): same group, a shareable type, not older than the time
        /// window, not failed, not an expired disappearing message. Returns them newest first, at most <c>Limit</c> (capped at 100).
        /// </summary>
        public static List<WebMessageInfo> SelectGroupHistoryMessages(string groupJid, IEnumerable<WebMessageInfo> messages, SelectGroupHistoryOptions? options = null)
        {
            var now = options?.Now ?? NowSeconds();
            var limit = options?.Limit ?? GroupHistoryMessageCountLimit;
            var timeLimitSeconds = options?.TimeLimitSeconds ?? GroupHistoryTimeLimitSeconds;
            var group = JidNormalizedUser(groupJid);
            var oldest = now - timeLimitSeconds;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var selected = new List<WebMessageInfo>();
            foreach (var msg in messages)
            {
                var id = msg.Key?.Id;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(msg.Key!.RemoteJid) || JidNormalizedUser(msg.Key.RemoteJid) != group)
                {
                    continue;
                }

                var t = Timestamp(msg);
                if (t == 0 || t < oldest || t > now)
                {
                    continue;
                }

                // WA Web also skips own messages still waiting for the server ack. Baileys returns sent messages as PENDING and many stores never
                // update them, so only failures are skipped.
                if (msg.HasStatus && msg.Status == WebMessageInfo.Types.Status.Error)
                {
                    continue;
                }

                if (IsExpiredDisappearingMessage(msg, now) || !IsGroupHistoryShareableMessage(msg))
                {
                    continue;
                }

                var dedupeKey = $"{id}:{msg.Key.Participant ?? ""}:{(msg.Key.FromMe ? 1 : 0)}";
                if (!seen.Add(dedupeKey))
                {
                    continue;
                }

                selected.Add(msg);
            }

            // a stable sort, as Array.sort
            return selected
                .OrderByDescending(Timestamp)
                .Take((int)Math.Max(0, Math.Min(limit, GroupHistoryMessageCountLimit)))
                .ToList();
        }

        private static string KeyIdentity(MessageKey key) => $"{key.Id}:{(key.FromMe ? "me" : JidNormalizedUser(key.Participant ?? ""))}";

        /// <summary>
        /// Picks the pinned messages WA Web adds as <c>outOfWindowPinnedMessages</c> (WAWebRetrieveOutOfWindowPinsForBundle): of the most recent
        /// <c>limit</c> pins, those not already in the bundle, older than the time window, of a shareable type and not media (image, video, audio,
        /// voice note, video note, document, sticker). <paramref name="pinned"/> are the messages currently pinned in the group, most recently pinned first.
        /// </summary>
        public static List<WebMessageInfo> SelectOutOfWindowPinnedMessages(string groupJid, IEnumerable<WebMessageInfo> pinned, IEnumerable<WebMessageInfo> inWindow, SelectGroupHistoryOptions? options = null, int limit = GroupHistoryPinLimit)
        {
            var now = options?.Now ?? NowSeconds();
            var timeLimitSeconds = options?.TimeLimitSeconds ?? GroupHistoryTimeLimitSeconds;
            var group = JidNormalizedUser(groupJid);
            var inWindowKeys = new HashSet<string>(inWindow.Where(m => m.Key != null).Select(m => KeyIdentity(m.Key)), StringComparer.Ordinal);
            var oldest = now - timeLimitSeconds;
            return pinned.Take(limit).Where(msg =>
            {
                if (string.IsNullOrEmpty(msg.Key?.Id) || inWindowKeys.Contains(KeyIdentity(msg.Key)) || string.IsNullOrEmpty(msg.Key.RemoteJid)) return false;
                if (JidNormalizedUser(msg.Key.RemoteJid) != group) return false;
                var t = Timestamp(msg);
                if (t == 0 || t >= oldest) return false;
                if (IsExpiredDisappearingMessage(msg, now)) return false;
                var content = NormalizeMessageContent(msg.Message);
                var isMedia = content?.ImageMessage != null
                    || content?.VideoMessage != null
                    || content?.AudioMessage != null
                    || content?.PtvMessage != null
                    || content?.DocumentMessage != null
                    || content?.StickerMessage != null;
                return !isMedia && IsGroupHistoryShareableMessage(msg);
            }).ToList();
        }

        /// <summary>
        /// Groups poll add-option messages into <c>uncountedAssociatedMessageLists</c>, one list per poll, with association type POLL_ADD_OPTION. Only
        /// options of polls in <paramref name="shared"/> are kept. Each message needs <c>message.pollAddOptionMessage</c> and
        /// <c>messageContextInfo.messageAssociation.parentMessageKey</c>.
        /// </summary>
        public static List<GroupHistoryAssociatedMessageList> BuildPollAddOptionLists(IEnumerable<WebMessageInfo> shared, IEnumerable<WebMessageInfo> pollAddOptions, long? now = null)
        {
            var currentTime = now ?? NowSeconds();
            var sharedById = new Dictionary<string, List<MessageKey>>(StringComparer.Ordinal);
            foreach (var msg in shared)
            {
                var key = msg.Key;
                var content = NormalizeMessageContent(msg.Message);
                var isPoll = content?.PollCreationMessage != null
                    || content?.PollCreationMessageV2 != null
                    || content?.PollCreationMessageV3 != null
                    || content?.PollCreationMessageV5 != null
                    || content?.PollCreationMessageV6 != null;
                if (string.IsNullOrEmpty(key?.Id) || !isPoll) continue;
                // the key as ToGroupHistoryWebMessageInfo writes it, so a list points at the poll the bundle carries
                var author = key.FromMe ? null : FirstNonEmpty(key.Participant, msg.Participant);
                var wireKey = new MessageKey { RemoteJid = key.RemoteJid, FromMe = key.FromMe, Id = key.Id };
                if (author != null) wireKey.Participant = author;
                if (!sharedById.TryGetValue(key.Id, out var sameId)) sharedById[key.Id] = sameId = new List<MessageKey>();
                sameId.Add(wireKey);
            }

            // the shared poll a child points at: same group, same ID and, when the ID is ambiguous, same author
            MessageKey? FindParent(WebMessageInfo child, MessageKey parent)
            {
                var candidates = (sharedById.GetValueOrDefault(parent.Id) ?? [])
                    .Where(key => !string.IsNullOrEmpty(key.RemoteJid) && !string.IsNullOrEmpty(child.Key?.RemoteJid) && AreJidsSameUser(key.RemoteJid, child.Key.RemoteJid))
                    .ToList();
                bool SameAuthor(MessageKey key)
                    => key.FromMe || parent.FromMe
                        ? key.FromMe == parent.FromMe
                        : !string.IsNullOrEmpty(parent.Participant) && AreJidsSameUser(NullIfEmpty(key.Participant), parent.Participant);
                // a parent that names its author must match it; an ID-only parent may use the only candidate
                if (parent.FromMe || !string.IsNullOrEmpty(parent.Participant)) return candidates.FirstOrDefault(SameAuthor);
                return candidates.Count == 1 ? candidates[0] : null;
            }

            var lists = new Dictionary<string, GroupHistoryAssociatedMessageList>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var msg in pollAddOptions)
            {
                var parent = msg.Message?.MessageContextInfo?.MessageAssociation?.ParentMessageKey;
                if (msg.Message?.PollAddOptionMessage == null || string.IsNullOrEmpty(parent?.Id) || IsExpiredDisappearingMessage(msg, currentTime))
                {
                    continue;
                }

                var poll = FindParent(msg, parent);
                if (poll == null)
                {
                    continue;
                }

                var listKey = $"{poll.Id}:{(poll.FromMe ? "me" : poll.Participant)}";
                if (!lists.TryGetValue(listKey, out var list))
                {
                    list = new GroupHistoryAssociatedMessageList { ParentMessage = poll, AssociationType = PollAddOptionAssociation };
                    lists[listKey] = list;
                    order.Add(listKey);
                }

                list.Messages.Add(ToGroupHistoryWebMessageInfo(msg));
            }

            return order.Select(k => lists[k]).ToList();
        }

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

        private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v));

        /// <summary>
        /// Converts a stored message into the <c>WebMessageInfo</c> WA Web puts in a bundle. Only the fields WAWebMessagePluginGenerateWebMessageInfo
        /// writes are kept, so receipts and other local state are not shared.
        /// </summary>
        public static WebMessageInfo ToGroupHistoryWebMessageInfo(WebMessageInfo msg)
        {
            var participant = msg.Key.FromMe ? null : FirstNonEmpty(msg.Key.Participant, msg.HasParticipant ? msg.Participant : null);
            var key = new MessageKey { FromMe = msg.Key.FromMe };
            if (msg.Key.HasRemoteJid) key.RemoteJid = msg.Key.RemoteJid;
            if (msg.Key.HasId) key.Id = msg.Key.Id;
            if (participant != null) key.Participant = participant;
            var info = new WebMessageInfo
            {
                Key = key,
                Status = WebMessageInfo.Types.Status.Pending,
            };
            if (msg.Message != null) info.Message = msg.Message;
            if (msg.HasMessageTimestamp) info.MessageTimestamp = msg.MessageTimestamp;
            if (participant != null) info.Participant = participant;

            if (msg.HasEphemeralStartTimestamp) info.EphemeralStartTimestamp = msg.EphemeralStartTimestamp;
            if (msg.HasEphemeralDuration) info.EphemeralDuration = msg.EphemeralDuration;
            if (msg.HasRevokeMessageTimestamp) info.RevokeMessageTimestamp = msg.RevokeMessageTimestamp;
            info.Reactions.AddRange(msg.Reactions);
            info.PollUpdates.AddRange(msg.PollUpdates);
            if (msg.PinInChat != null) info.PinInChat = msg.PinInChat;
            info.EventResponses.AddRange(msg.EventResponses);
            if (msg.KeepInChat != null) info.KeepInChat = msg.KeepInChat;
            if (msg.HasMessageSecret) info.MessageSecret = msg.MessageSecret;
            if (msg.CommentMetadata != null) info.CommentMetadata = msg.CommentMetadata;

            if (msg.HasMessageStubType && msg.MessageStubType == WebMessageInfo.Types.StubType.Revoke)
            {
                info.MessageStubType = msg.MessageStubType;
            }

            return info;
        }

        // ------------------------------------------------------------------------------------------------ validation

        /// <summary>WAWebMessageHistoryValidation.validateMessageHistoryBundle; throws a 400 <see cref="Boom"/> when invalid.</summary>
        public static void ValidateMessageHistoryBundle(Message.Types.MessageHistoryBundle bundle)
        {
            static void Fail(string reason) => throw new Boom($"invalid message history bundle: {reason}", new BoomData(400));

            if (bundle.Mimetype != GroupHistoryMimetype) Fail("mimetype");
            if (bundle.FileSha256.Length != 32) Fail("fileSha256");
            if (bundle.MediaKey.Length != 32) Fail("mediaKey");
            if (bundle.FileEncSha256.Length != 32) Fail("fileEncSha256");
            ValidateMessageHistoryMetadata(bundle.MessageHistoryMetadata);
        }

        /// <summary>WAWebMessageHistoryValidation (shared by bundles and notices).</summary>
        public static void ValidateMessageHistoryMetadata(Message.Types.MessageHistoryMetadata? metadata)
        {
            if (metadata == null)
            {
                throw new Boom("invalid message history: missing metadata", new BoomData(400));
            }

            if (metadata.HistoryReceivers.Count == 0)
            {
                throw new Boom("invalid message history: no historyReceivers", new BoomData(400));
            }

            if (!metadata.HasOldestMessageTimestampInWindow)
            {
                throw new Boom("invalid message history: missing oldest message timestamp", new BoomData(400));
            }

            if (!(metadata.MessageCount > 0))
            {
                throw new Boom("invalid message history: messageCount must be positive", new BoomData(400));
            }
        }

        /// <summary>Whether one of my ids is in the bundle's <c>historyReceivers</c> (compared by user, ignoring the device).</summary>
        public static bool IsGroupHistoryReceiver(Message.Types.MessageHistoryMetadata? metadata, IEnumerable<string?> meIds)
        {
            var ids = meIds.Where(id => !string.IsNullOrEmpty(id)).ToList();
            return metadata != null && metadata.HistoryReceivers.Any(jid => ids.Any(me => AreJidsSameUser(jid, me)));
        }

        // ------------------------------------------------------------------------------------------------ download

        /// <summary>
        /// A write-only sink that fails once more than <see cref="GroupHistoryMaxDownloadBytes"/> arrive, so a hostile bundle cannot fill the memory.
        /// </summary>
        private sealed class LimitedMemoryStream(int limit) : MemoryStream
        {
            public override void Write(byte[] buffer, int offset, int count)
            {
                Check(count);
                base.Write(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                Check(buffer.Length);
                base.Write(buffer);
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Check(buffer.Length);
                return base.WriteAsync(buffer, cancellationToken);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Check(count);
                return base.WriteAsync(buffer, offset, count, cancellationToken);
            }

            private void Check(int count)
            {
                if (Length + count > limit)
                {
                    throw new Boom("group history bundle exceeds the download size limit", new BoomData(413));
                }
            }
        }

        /// <summary>Downloads, decrypts, inflates and decodes a bundle.</summary>
        public static async Task<GroupHistory> DownloadGroupHistoryBundle(Message.Types.MessageHistoryBundle bundle, MediaDownloadOptions? options = null, HttpClient? client = null, CancellationToken ct = default)
        {
            ValidateMessageHistoryBundle(bundle);
            var url = MediaMessageUtil.GetUrlFromDirectPath(bundle.DirectPath, options?.Host ?? MediaMessageUtil.DefaultMediaHost);
            var keys = MediaMessageUtil.GetMediaKeys(bundle.MediaKey.ToByteArray(), "group-history");
            await using var output = new LimitedMemoryStream(GroupHistoryMaxDownloadBytes);
            // written as it is decrypted, so the size limit stops an oversized bundle early; the output is only used after the MAC checked out
            await MediaMessageUtil.DownloadEncryptedContentAsync(url, keys, options ?? new MediaDownloadOptions(), output, bundle.FileEncSha256.ToByteArray(), stageOutput: false, client: client, ct: ct).ConfigureAwait(false);

            var compressed = output.ToArray();
            var digest = SHA256.HashData(compressed);
            if (!CryptographicOperations.FixedTimeEquals(digest, bundle.FileSha256.ToByteArray()))
            {
                throw new Boom("group history bundle fileSha256 mismatch", new BoomData(400));
            }

            return DecodeGroupHistory(DecompressGroupHistory(compressed));
        }

        // ------------------------------------------------------------------------------------------------ import

        /// <summary>
        /// Turns a decoded bundle into messages of the group, the way WAWebGroupHistoryBundleProcessor does:
        /// the remote jid is always the bundle's group; a message the bundle sender sent (<c>fromMe</c> in the bundle) gets <c>participant</c> = bundle
        /// sender; other messages keep their participant and are <c>fromMe</c> when the participant is me; expired disappearing messages and messages
        /// older than twice the receiver window are dropped; each message gets <c>groupHistoryIndividualMessageInfo.bundleMessageKey</c> = the bundle's key.
        /// Messages, out-of-window pins, comments, poll add-options and the theme message are all returned, newest first.
        /// </summary>
        public static List<WebMessageInfo> ProcessGroupHistoryBundle(WebMessageInfo bundleMessage, GroupHistory history, string meId, string? meLid = null, long? now = null)
        {
            var currentTime = now ?? NowSeconds();
            var groupJid = bundleMessage.Key?.RemoteJid;
            if (string.IsNullOrEmpty(groupJid) || !IsJidGroup(groupJid))
            {
                throw new Boom("group history bundle is not from a group", new BoomData(400));
            }

            var bundleSender = FirstNonEmpty(bundleMessage.Key!.Participant, bundleMessage.HasParticipant ? bundleMessage.Participant : null);
            if (bundleSender == null)
            {
                throw new Boom("group history bundle has no sender", new BoomData(400));
            }

            var bundleKey = new MessageKey { RemoteJid = groupJid, FromMe = bundleMessage.Key.FromMe, Participant = bundleSender };
            if (bundleMessage.Key.HasId) bundleKey.Id = bundleMessage.Key.Id;

            bool IsMe(string jid) => AreJidsSameUser(jid, meId) || (!string.IsNullOrEmpty(meLid) && AreJidsSameUser(jid, meLid));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<WebMessageInfo>();
            var all = new List<(WebMessageInfo M, bool SkipAgeCheck, MessageKey? ListParent)>();
            all.AddRange(history.Messages.Select(m => (m, false, (MessageKey?)null)));
            all.AddRange((history.OutOfWindowPinnedMessages ?? []).Select(m => (m, true, (MessageKey?)null)));
            // WA Web does not read these two yet; they are imported like the other messages
            all.AddRange((history.CommentMessages ?? []).Select(m => (m, false, (MessageKey?)null)));
            if (history.ThemeMessage != null) all.Add((history.ThemeMessage, true, null));
            // WAWebGroupHistoryBundleProcessor reads only the poll add-option lists of uncountedAssociatedMessageLists
            foreach (var list in (history.UncountedAssociatedMessageLists ?? []).Where(l => l.AssociationType == PollAddOptionAssociation))
            {
                all.AddRange(list.Messages.Where(m => m.Message?.PollAddOptionMessage != null).Select(m => (m, false, list.ParentMessage)));
            }

            MessageKey? TranslateKey(MessageKey key, string? participant)
            {
                if (string.IsNullOrEmpty(key.Id)) return null;
                if (key.FromMe) return new MessageKey { RemoteJid = groupJid, FromMe = false, Id = key.Id, Participant = bundleSender };
                if (string.IsNullOrEmpty(participant)) return null;
                return new MessageKey { RemoteJid = groupJid, FromMe = IsMe(participant), Id = key.Id, Participant = participant };
            }

            // an embedded key from the bundle sender's view, rewritten for me; kept as is when it names no author
            MessageKey TranslateEmbeddedKey(MessageKey key) => TranslateKey(key, NullIfEmpty(key.Participant)) ?? key;

            // keys of the messages imported so far, by ID; comments are read after the messages and pins
            var importedById = new Dictionary<string, List<MessageKey>>(StringComparer.Ordinal);

            foreach (var (m, skipAgeCheck, listParent) in all)
            {
                var id = m.Key?.Id;
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                bool fromMe;
                string? participant;
                if (m.Key!.FromMe)
                {
                    fromMe = false;
                    participant = bundleSender;
                }
                else
                {
                    participant = FirstNonEmpty(m.Key.Participant, m.HasParticipant ? m.Participant : null);
                    if (participant == null)
                    {
                        continue;
                    }

                    fromMe = IsMe(participant);
                }

                var t = Timestamp(m);
                if (IsExpiredDisappearingMessage(m, currentTime))
                {
                    continue;
                }

                // a record without a timestamp cannot be placed in the window; only pins and the theme are exempt
                if (!skipAgeCheck && (!(t > 0) || t + 2 * GroupHistoryReceiverTimeLimitSeconds < currentTime))
                {
                    continue;
                }

                var dedupeKey = $"{id}:{participant}";
                if (!seen.Add(dedupeKey))
                {
                    continue;
                }

                var msg = m;
                // WAWebGroupHistoryBundleProcessor rewrites an association's parent key the same way, with the child's author
                var association = msg.Message?.MessageContextInfo?.MessageAssociation;
                var parentKey = association?.ParentMessageKey != null
                    ? TranslateKey(association.ParentMessageKey, m.Key.FromMe ? bundleSender : participant)
                    : null;
                if (association != null && parentKey != null)
                {
                    association.ParentMessageKey = parentKey;
                }

                // WA Web does not read these keys from a bundle yet; rewritten so they point at the imported parents
                var author = m.Key.FromMe ? bundleSender : participant;
                var pollAddOption = msg.Message?.PollAddOptionMessage;
                var rawPollKey = pollAddOption?.PollCreationMessageKey;
                // an ID-only poll key refers to the poll the list hangs off, which names the real author
                MessageKey? pollKey = null;
                if (rawPollKey != null)
                {
                    pollKey = !string.IsNullOrEmpty(rawPollKey.Participant) || rawPollKey.FromMe
                        ? TranslateKey(rawPollKey, NullIfEmpty(rawPollKey.Participant))
                        : listParent != null && listParent.Id == rawPollKey.Id
                            ? TranslateKey(listParent, NullIfEmpty(listParent.Participant) ?? author)
                            : TranslateKey(rawPollKey, author);
                }

                if (pollAddOption != null && pollKey != null)
                {
                    pollAddOption.PollCreationMessageKey = pollKey;
                }

                var rawCommentParent = msg.CommentMetadata?.CommentParentKey;
                MessageKey? commentParentKey = null;
                if (rawCommentParent != null)
                {
                    if (!string.IsNullOrEmpty(rawCommentParent.Participant) || rawCommentParent.FromMe)
                    {
                        commentParentKey = TranslateKey(rawCommentParent, NullIfEmpty(rawCommentParent.Participant));
                    }
                    else
                    {
                        // an ID-only parent is the bundled message with that ID, when exactly one has it
                        MessageKey? bundled = !string.IsNullOrEmpty(rawCommentParent.Id) && importedById.TryGetValue(rawCommentParent.Id, out var sameIdKeys) && sameIdKeys.Count == 1
                            ? sameIdKeys[0]
                            : null;
                        commentParentKey = bundled ?? TranslateKey(rawCommentParent, author);
                    }
                }

                if (msg.CommentMetadata != null && commentParentKey != null)
                {
                    msg.CommentMetadata.CommentParentKey = commentParentKey;
                }

                // keys of votes, reactions, event responses and pins are relative to the bundle sender, as the message key is
                foreach (var update in msg.PollUpdates)
                {
                    if (update.PollUpdateMessageKey != null)
                    {
                        update.PollUpdateMessageKey = TranslateEmbeddedKey(update.PollUpdateMessageKey);
                    }
                }

                foreach (var reaction in msg.Reactions)
                {
                    if (reaction.Key != null)
                    {
                        reaction.Key = TranslateEmbeddedKey(reaction.Key);
                    }
                }

                foreach (var response in msg.EventResponses)
                {
                    if (response.EventResponseMessageKey != null)
                    {
                        response.EventResponseMessageKey = TranslateEmbeddedKey(response.EventResponseMessageKey);
                    }
                }

                if (msg.PinInChat?.Key != null)
                {
                    msg.PinInChat.Key = TranslateEmbeddedKey(msg.PinInChat.Key);
                }

                // targets inside the content are also relative to the bundle sender; imported messages skip the receive path
                var content = NormalizeMessageContent(msg.Message);
                if (content?.PollUpdateMessage?.PollCreationMessageKey != null)
                {
                    content.PollUpdateMessage.PollCreationMessageKey = TranslateEmbeddedKey(content.PollUpdateMessage.PollCreationMessageKey);
                }

                if (content?.EncEventResponseMessage?.EventCreationMessageKey != null)
                {
                    content.EncEventResponseMessage.EventCreationMessageKey = TranslateEmbeddedKey(content.EncEventResponseMessage.EventCreationMessageKey);
                }

                msg.Key = new MessageKey { RemoteJid = groupJid, FromMe = fromMe, Id = id, Participant = participant };
                if (!importedById.TryGetValue(id, out var imported)) importedById[id] = imported = new List<MessageKey>();
                imported.Add(msg.Key);
                msg.Participant = participant;
                msg.Status = fromMe ? WebMessageInfo.Types.Status.ServerAck : WebMessageInfo.Types.Status.Read;
                msg.GroupHistoryIndividualMessageInfo = new GroupHistoryIndividualMessageInfo
                {
                    BundleMessageKey = bundleKey,
                    EditedAfterReceivedAsHistory = false,
                };
                result.Add(msg);
            }

            // newest first, as messaging-history.set delivers messages; pins, comments and lists are interleaved by time
            return result.OrderByDescending(Timestamp).ToList();
        }

        // ------------------------------------------------------------------------------------------------ reporting tokens

        /// <summary>Each bundled <c>WebMessageInfo</c> as raw bytes, in the order WA Web reads them (messages, lists, comments, pins).</summary>
        private static List<byte[]> ListBundledMessageBytes(byte[] encodedHistory)
        {
            var messages = new List<byte[]>();
            var comments = new List<byte[]>();
            var pins = new List<byte[]>();
            var lists = new List<byte[]>();
            var input = new CodedInputStream(encodedHistory);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                var field = WireFormat.GetTagFieldNumber(tag);
                if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                {
                    input.SkipLastField();
                    continue;
                }

                var value = input.ReadBytes().ToByteArray();
                switch (field)
                {
                    case 1: messages.Add(value); break;
                    case 2:
                        {
                            var inner = new CodedInputStream(value);
                            uint innerTag;
                            while ((innerTag = inner.ReadTag()) != 0)
                            {
                                if (WireFormat.GetTagFieldNumber(innerTag) == 1 && WireFormat.GetTagWireType(innerTag) == WireFormat.WireType.LengthDelimited)
                                {
                                    lists.Add(inner.ReadBytes().ToByteArray());
                                }
                                else
                                {
                                    inner.SkipLastField();
                                }
                            }

                            break;
                        }

                    case 3: comments.Add(value); break;
                    case 4: pins.Add(value); break;
                }
            }

            return [.. messages, .. lists, .. comments, .. pins];
        }

        /// <summary>
        /// Reporting tokens for the messages of a bundle, as WAWebGroupHistoryReportingTokenGenerator builds them: for each bundled message,
        /// HMAC-SHA256 (16 bytes) over its reporting content with a key derived from the bundle's messageSecret, the bundled message id, my LID user jid
        /// and the group jid. <paramref name="encodedHistory"/> is the uncompressed <c>GroupHistory</c> exactly as it goes into the bundle.
        /// </summary>
        public static List<GroupHistoryReportingToken> GenerateGroupHistoryReportingTokens(byte[] encodedHistory, byte[] bundleMessageSecret, string senderJid, string groupJid)
        {
            var tokens = new List<GroupHistoryReportingToken>();
            foreach (var infoBytes in ListBundledMessageBytes(encodedHistory))
            {
                string? stanzaId = null;
                byte[]? messageBytes = null;
                var input = new CodedInputStream(infoBytes);
                uint tag;
                while ((tag = input.ReadTag()) != 0)
                {
                    var field = WireFormat.GetTagFieldNumber(tag);
                    if (WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited && field == 1)
                    {
                        stanzaId = NullIfEmpty(MessageKey.Parser.ParseFrom(input.ReadBytes()).Id);
                    }
                    else if (WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited && field == 2)
                    {
                        messageBytes = input.ReadBytes().ToByteArray();
                    }
                    else
                    {
                        input.SkipLastField();
                    }
                }

                if (stanzaId == null)
                {
                    continue;
                }

                var content = messageBytes != null ? ReportingUtils.GetReportingTokenContent(messageBytes) : null;
                if (content == null)
                {
                    // WAWebGroupHistoryReportingTokenGenerator keeps the id without a token below version 3
                    tokens.Add(new GroupHistoryReportingToken(stanzaId));
                    continue;
                }

                var key = ReportingUtils.GetReportingTokenKey(bundleMessageSecret, stanzaId, senderJid, groupJid);
                var token = HMACSHA256.HashData(key, content).AsSpan(0, 16).ToArray();
                tokens.Add(new GroupHistoryReportingToken(stanzaId, token, GroupHistoryReportingTokenVersion));
            }

            return tokens;
        }

        /// <summary>The <c>&lt;reporting&gt;</c> node of a bundle (WAWebGroupHistoryReportingTokenUtils.buildGroupHistoryReportingMessageStanza), null without tokens.</summary>
        public static BinaryNode? BuildGroupHistoryReportingNode(IReadOnlyList<GroupHistoryReportingToken> tokens)
        {
            if (tokens.Count == 0)
            {
                return null;
            }

            return new BinaryNode()
            {
                tag = "reporting",
                content = tokens.Select(token =>
                {
                    var node = new BinaryNode() { tag = "message", attrs = { { "id", token.StanzaId } } };
                    if (token.ReportingToken != null && token.Version is { } version)
                    {
                        node.content = new[] { new BinaryNode("reporting_token", token.ReportingToken) { attrs = { { "v", version.ToString() } } } };
                    }

                    return node;
                }).ToArray(),
            };
        }
    }
}
