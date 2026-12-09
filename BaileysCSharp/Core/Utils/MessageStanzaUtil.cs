using BaileysCSharp.Core.WABinary;
using Proto;
using static BaileysCSharp.Core.Utils.MessageUtil;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Stanza decisions of Baileys <c>relayMessage</c> that depend only on the message content.</summary>
    public static class MessageStanzaUtil
    {
        private static readonly HashSet<Message.Types.SecretEncryptedMessage.Types.SecretEncType> HiddenSecretEncTypes =
        [
            Message.Types.SecretEncryptedMessage.Types.SecretEncType.EventEdit,
            Message.Types.SecretEncryptedMessage.Types.SecretEncType.MessageEdit,
        ];

        private static readonly HashSet<Message.Types.ProtocolMessage.Types.Type> HiddenProtocolTypes =
        [
            Message.Types.ProtocolMessage.Types.Type.EphemeralSyncResponse,
            Message.Types.ProtocolMessage.Types.Type.RequestWelcomeMessage,
            Message.Types.ProtocolMessage.Types.Type.GroupMemberLabelChange,
        ];

        /// <summary>
        /// Baileys <c>shouldHideDecryptFail</c>: whether a recipient that cannot decrypt this message should hide it instead of showing a
        /// "waiting for this message" placeholder (WA Web <c>decryptFailAttributeFromProtobuf</c>).
        /// </summary>
        public static bool ShouldHideDecryptFail(Message? message)
        {
            var content = NormalizeMessageContent(message);
            if (content == null)
            {
                return false;
            }

            var protocol = content.ProtocolMessage;
            return content.ReactionMessage != null
                || content.EncReactionMessage != null
                || content.PollUpdateMessage?.Vote != null
                || content.KeepInChatMessage != null
                || content.EditedMessage != null
                || content.PinInChatMessage != null
                || content.BotInvokeMessage?.Message?.ProtocolMessage?.Type == Message.Types.ProtocolMessage.Types.Type.RequestWelcomeMessage
                || content.EncEventResponseMessage != null
                || (content.SecretEncryptedMessage != null && HiddenSecretEncTypes.Contains(content.SecretEncryptedMessage.SecretEncType))
                || content.MessageHistoryNotice != null
                || content.StatusNotificationMessage != null
                || (protocol != null && (protocol.EditedMessage != null || HiddenProtocolTypes.Contains(protocol.Type)));
        }

        /// <summary>Baileys <c>isViewOnceMedia</c>: view once image, video, round video or audio (also inside an ephemeral wrapper); a view once wrapper around anything else does not count.</summary>
        public static bool IsViewOnceMedia(Message? message)
        {
            if (message == null)
            {
                return false;
            }

            var inner = message.EphemeralMessage?.Message ?? message;
            var wrapped = (inner.ViewOnceMessage ?? inner.ViewOnceMessageV2 ?? inner.ViewOnceMessageV2Extension)?.Message;
            return wrapped != null && (wrapped.ImageMessage != null || wrapped.VideoMessage != null || wrapped.PtvMessage != null || wrapped.AudioMessage != null);
        }

        /// <summary>The <c>&lt;meta view_once="true"/&gt;</c> node WA Web adds to view once media stanzas (<c>WAWebSendMsgMetaNode</c>).</summary>
        public static BinaryNode ViewOnceMetaNode()
        {
            var meta = new BinaryNode("meta");
            meta.attrs["view_once"] = "true";
            return meta;
        }

        /// <summary>The name of the native flow a response answers (<c>interactiveResponseMessage.nativeFlowResponseMessage.name</c>), if any.</summary>
        public static string? NativeFlowResponseName(Message? message)
        {
            var name = NormalizeMessageContent(message)?.InteractiveResponseMessage?.NativeFlowResponseMessage?.Name;
            return string.IsNullOrEmpty(name) ? null : name;
        }

        /// <summary>
        /// The attributes the first send puts on every <c>&lt;enc&gt;</c> node (Baileys <c>extraAttrs</c>): <c>mediatype</c>,
        /// <c>native_flow_name</c> and <c>decrypt-fail</c>.
        /// </summary>
        public static Dictionary<string, string> BuildEncAttrs(Message message, string? mediaType)
        {
            var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(mediaType))
            {
                attrs["mediatype"] = mediaType;
            }

            // WA Web tags native flow responses so the receiver can match them to the flow (WAWebBackendJobsCommon)
            var nativeFlowName = NativeFlowResponseName(message);
            if (nativeFlowName != null)
            {
                attrs["native_flow_name"] = nativeFlowName;
            }

            if (ShouldHideDecryptFail(message))
            {
                attrs["decrypt-fail"] = "hide";
            }

            return attrs;
        }

        /// <summary>
        /// The <c>&lt;enc&gt;</c> node of a single-device retry resend: the same <c>mediatype</c> and <c>decrypt-fail</c> as the first send,
        /// plus the retry <c>count</c> (<c>phash</c> and <c>native_flow_name</c> describe a fan-out or the first send and are not repeated).
        /// </summary>
        public static BinaryNode BuildRetryEncNode(string type, byte[] ciphertext, ulong count, IReadOnlyDictionary<string, string> encAttrs)
        {
            var enc = new BinaryNode("enc", ciphertext);
            enc.attrs["v"] = "2";
            enc.attrs["type"] = type;
            enc.attrs["count"] = count.ToString();
            if (encAttrs.TryGetValue("mediatype", out var mediaType) && mediaType.Length > 0) enc.attrs["mediatype"] = mediaType;
            if (encAttrs.TryGetValue("decrypt-fail", out var decryptFail) && decryptFail.Length > 0) enc.attrs["decrypt-fail"] = decryptFail;
            return enc;
        }
    }
}
