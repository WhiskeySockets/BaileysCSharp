using BaileysCSharp.Core.Exceptions;
using Google.Protobuf.Reflection;
using Proto;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>What <see cref="GroupStatusUtil.GetStatusMention"/> reads from a status mention notice.</summary>
    public sealed record StatusMention(string? StatusId, MessageKey? StatusKey, bool IsGroupMention);

    /// <summary>Port of Baileys <c>Utils/group-status.ts</c>: group status wrapping and status mention notices.</summary>
    public static class GroupStatusUtil
    {
        /// <summary>
        /// Baileys <c>MAX_STATUS_MENTIONS</c>: the most targets WA accepts in one status <c>&lt;mentioned_users&gt;</c> list
        /// (WASmaxStatusPublishPostBroadcastStatusRPC, <c>REPEATED_CHILD(..., 1, 5)</c>).
        /// </summary>
        public const int MaxStatusMentions = 5;

        /// <summary>
        /// Content that refers to another message instead of being a post. WA Web sends these to a group status as plain group messages with
        /// <c>&lt;meta is_group_status="true"&gt;</c> (WAWebAddonSendProcess), so they are never wrapped in <c>groupStatusMessageV2</c>.
        /// </summary>
        private static readonly HashSet<string> UnwrappedGroupStatusKeys = new(StringComparer.Ordinal)
        {
            "reactionMessage",
            "encReactionMessage",
            "protocolMessage",
            "pollUpdateMessage",
            "encCommentMessage",
            "commentMessage",
            "encEventResponseMessage",
            "secretEncryptedMessage",
            "keepInChatMessage",
            "pinInChatMessage",
            "senderKeyDistributionMessage",
            "groupStatusMessageV2",
            "groupStatusMessage",
        };

        /// <summary>Keys whose value is a <c>FutureProofMessage</c> wrapping the real content (view once, document with caption, ...).</summary>
        private static readonly HashSet<string> FutureProofKeys = new(StringComparer.Ordinal)
        {
            "ephemeralMessage",
            "viewOnceMessage",
            "viewOnceMessageV2",
            "viewOnceMessageV2Extension",
            "documentWithCaptionMessage",
        };

        /// <summary>The message typed fields that are set, in field number order.</summary>
        private static IEnumerable<(FieldDescriptor Field, Google.Protobuf.IMessage Value)> SetContentFields(Message message)
        {
            foreach (var field in Message.Descriptor.Fields.InFieldNumberOrder())
            {
                if (field.FieldType == FieldType.Message && field.Accessor.GetValue(message) is Google.Protobuf.IMessage value)
                {
                    yield return (field, value);
                }
            }
        }

        /// <summary>
        /// Baileys <c>isGroupStatusAddon</c>: true when the message is an addon or protocol message that must not be wrapped as a group status
        /// post. Looks inside future-proof wrappers, so <c>ephemeralMessage { protocolMessage }</c> counts as an addon.
        /// </summary>
        public static bool IsGroupStatusAddon(Message message)
        {
            foreach (var (field, value) in SetContentFields(message))
            {
                if (UnwrappedGroupStatusKeys.Contains(field.Name)) return true;

                if (FutureProofKeys.Contains(field.Name) && value is Message.Types.FutureProofMessage { Message: { } inner } && IsGroupStatusAddon(inner))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Baileys <c>markGroupStatusContent</c>: sets <c>contextInfo.isGroupStatus</c> on the first content of <paramref name="message"/> (a copy
        /// the caller owns), looking through future-proof wrappers such as <c>viewOnceMessage</c>.
        /// </summary>
        private static void MarkGroupStatusContent(Message message)
        {
            foreach (var (field, value) in SetContentFields(message))
            {
                if (FutureProofKeys.Contains(field.Name))
                {
                    if (value is Message.Types.FutureProofMessage { Message: { } wrapped })
                    {
                        MarkGroupStatusContent(wrapped);
                        return;
                    }

                    continue;
                }

                var contextField = field.MessageType.FindFieldByName("contextInfo");
                if (contextField != null)
                {
                    var context = contextField.Accessor.GetValue(value) is ContextInfo existing ? existing.Clone() : new ContextInfo();
                    context.IsGroupStatus = true;
                    contextField.Accessor.SetValue(value, context);
                }

                return;
            }
        }

        /// <summary>
        /// Baileys <c>wrapGroupStatusMessage</c>: wraps content as a group status post, <c>Message.groupStatusMessageV2 { message }</c> (WAE2E field
        /// 103, unwrapped by WAWebE2EProtoParser). <c>messageContextInfo</c> stays on the outer message, as WA Web does for <c>deviceSentMessage</c>.
        /// The inner content's <c>contextInfo.isGroupStatus</c> (ContextInfo field 66) is set when the content carries a context info; a plain
        /// <c>conversation</c> becomes an <c>extendedTextMessage</c>. Addons and protocol messages are returned unchanged. The argument is not modified.
        /// </summary>
        public static Message WrapGroupStatusMessage(Message message)
        {
            if (IsGroupStatusAddon(message))
            {
                return message;
            }

            var inner = message.Clone();
            var messageContextInfo = inner.MessageContextInfo;
            inner.MessageContextInfo = null;
            if (inner.HasConversation)
            {
                inner.ExtendedTextMessage = new Message.Types.ExtendedTextMessage { Text = inner.Conversation };
                inner.ClearConversation();
            }

            MarkGroupStatusContent(inner);

            var wrapped = new Message { GroupStatusMessageV2 = new Message.Types.FutureProofMessage { Message = inner } };
            if (messageContextInfo != null)
            {
                wrapped.MessageContextInfo = messageContextInfo;
            }

            return wrapped;
        }

        /// <summary>Baileys <c>hasGroupStatusWrapper</c>: the proto carries a group status post wrapper.</summary>
        public static bool HasGroupStatusWrapper(Message? message)
            => message?.GroupStatusMessageV2?.Message != null || message?.GroupStatusMessage?.Message != null;

        /// <summary>Baileys <c>isGroupStatusMessage</c>: a group status post, or an addon that arrived flagged as a group status.</summary>
        public static bool IsGroupStatusMessage(WebMessageInfo message)
            => message.IsGroupStatus || HasGroupStatusWrapper(message.Message);

        /// <summary>
        /// Baileys <c>generateStatusMentionMessage</c>: the notice sent to a target mentioned in a personal status. Groups get
        /// <c>groupStatusMentionMessage</c> (WAE2E field 92), users <c>statusMentionMessage</c> (field 87), both wrapping
        /// <c>protocolMessage { key, type: STATUS_MENTION_MESSAGE }</c>.
        /// </summary>
        public static Message GenerateStatusMentionMessage(MessageKey statusKey, string target)
        {
            if (string.IsNullOrEmpty(statusKey.Id))
            {
                throw new Boom("Status mention needs the status message ID", new BoomData(400));
            }

            var key = new MessageKey { Id = statusKey.Id };
            if (statusKey.HasRemoteJid) key.RemoteJid = statusKey.RemoteJid;
            if (statusKey.HasFromMe) key.FromMe = statusKey.FromMe;

            var inner = new Message.Types.FutureProofMessage
            {
                Message = new Message
                {
                    ProtocolMessage = new Message.Types.ProtocolMessage { Key = key, Type = Message.Types.ProtocolMessage.Types.Type.StatusMentionMessage },
                },
            };

            return IsJidGroup(target) ? new Message { GroupStatusMentionMessage = inner } : new Message { StatusMentionMessage = inner };
        }

        /// <summary>Baileys <c>getStatusMentionMetaAttrs</c>: the <c>&lt;meta&gt;</c> attributes of a status mention notice (WASmaxMessageDeliverRegularRPC, WASmaxMessagePublishIndividualRPC).</summary>
        public static Dictionary<string, string> GetStatusMentionMetaAttrs(string target)
            => IsJidGroup(target)
                ? new Dictionary<string, string> { ["is_group_status_mention"] = "true" }
                : new Dictionary<string, string> { ["is_status_mention"] = "true" };

        /// <summary>
        /// Baileys <c>getStatusMention</c>: reads a status mention notice. Returns the mentioned status ID and whether the notice points a group at
        /// the status, or null when the message is not a mention notice.
        /// </summary>
        public static StatusMention? GetStatusMention(Message? message)
        {
            var group = message?.GroupStatusMentionMessage?.Message?.ProtocolMessage;
            var user = message?.StatusMentionMessage?.Message?.ProtocolMessage;
            var protocol = group ?? user;
            if (protocol == null || protocol.Type != Message.Types.ProtocolMessage.Types.Type.StatusMentionMessage)
            {
                return null;
            }

            return new StatusMention(protocol.Key?.Id, protocol.Key, group != null);
        }
    }
}
