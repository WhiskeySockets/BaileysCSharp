using Google.Protobuf;
using LiteDB;
using Proto;

namespace BaileysCSharp.Core.Types.Messages
{

    public class MessageUpdate
    {
        public MessageKey Key { get; set; }
        public MessageUpdateModel Update { get; set; }

        /// <summary>
        /// C# extension: the complete updated message when the producer has one (legacy <c>EV.Message.Update</c> consumers receive full
        /// messages). Updates without a snapshot are only delivered to <c>messages.update</c> subscribers.
        /// </summary>
        public WebMessageInfo? Snapshot { get; set; }

        /// <summary>
        /// The revoked message's key from our side (Baileys <c>getRevokedMessageKey</c>). The revoke carries it from the revoker's side: an admin
        /// revoke names the original sender as <c>participant</c> (then <c>fromMe</c> is whether that is us, as PN or LID), otherwise the revoker
        /// is the sender and the key is the revoke's own with the revoked id.
        /// </summary>
        public static MessageKey GetRevokedMessageKey(MessageKey revokeKey, MessageKey targetKey, string? meId, string? meLid)
        {
            var sender = targetKey.Participant;
            var revoker = !string.IsNullOrEmpty(revokeKey.Participant) ? revokeKey.Participant : revokeKey.RemoteJid;
            if (!string.IsNullOrEmpty(sender) && !Utils.JidUtils.AreJidsSameUser(sender, revoker))
            {
                var isMe = (!string.IsNullOrEmpty(meId) && Utils.JidUtils.AreJidsSameUser(sender, meId))
                    || (!string.IsNullOrEmpty(meLid) && Utils.JidUtils.AreJidsSameUser(sender, meLid));
                return new MessageKey { RemoteJid = revokeKey.RemoteJid, Id = targetKey.Id, FromMe = isMe, Participant = sender };
            }

            var key = revokeKey.CloneWithExtras();
            key.Id = targetKey.Id;
            return key;
        }

        public static MessageUpdate FromRevoke(WebMessageInfo message, Message.Types.ProtocolMessage protocolMsg, string? meId = null, string? meLid = null)
        {
            var result = new MessageUpdate();
            // never the revoke message's own key object: its id stays the id of the revoke
            result.Key = GetRevokedMessageKey(message.Key, protocolMsg.Key, meId, meLid);

            result.Update = new MessageUpdateModel();
            result.Update.Message = null;
            result.Update.MessageStubType = message.MessageStubType;
            result.Update.Key = message.Key;

            return result;
        }
    }

    public class MessageUpdateModel
    {
        public Message? Message { get; set; }
        public WebMessageInfo.Types.StubType? MessageStubType { get; set; }
        public WebMessageInfo.Types.Status? Status { get; set; }
        /// <summary>Baileys <c>messageStubParameters</c> of an update (e.g. the error code of a failed ack).</summary>
        public IList<string>? MessageStubParameters { get; set; }
        public MessageKey Key { get; set; }
        public bool? Starred { get; set; }
        /// <summary>Baileys <c>pollUpdates</c>: decrypted votes for a poll creation message.</summary>
        public IList<PollUpdate>? PollUpdates { get; set; }
        /// <summary>Baileys <c>eventResponses</c>: decrypted responses to an event creation message.</summary>
        public IList<EventResponse>? EventResponses { get; set; }
        /// <summary>Baileys <c>messageTimestamp</c> of an update: the edit time of a decrypted secret-encrypted edit, in seconds.</summary>
        public ulong? MessageTimestamp { get; set; }
    }
}
