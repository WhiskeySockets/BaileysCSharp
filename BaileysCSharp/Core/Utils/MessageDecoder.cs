using Proto;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.JidUtils;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{

    /// <summary>Baileys <c>WAMessage.statusKind</c> values.</summary>
    public static class StatusKinds
    {
        public const string Personal = "personal";
        public const string Group = "group";
        public const string Channel = "channel";
    }

    public class MessageDecoder
    {
        /// <summary>
        /// Baileys <c>decodeMessageNode</c>: parses (does not decrypt) a message stanza. Handles PN, LID and hosted chats, groups,
        /// broadcasts and newsletters, and records the stanza's addressing information (<c>addressing_mode</c> and the alternate
        /// PN/LID of the sender) on the message key.
        /// </summary>
        /// <param name="statusSessionMode">Baileys <c>getStatusSessionMode</c> (0 never, 1 when the stanza says so (default), 2 same, 3 always for statuses).</param>
        public static MessageDecryptor DecryptMessageNode(BinaryNode stanza, string meId, string? meLid, SignalRepository repository, ILogger logger, int statusSessionMode = 1)
        {
            string chatId;
            string msgType;
            string author;
            var fromMe = false;

            var msgId = stanza.getattr("id");
            var from = stanza.getattr("from");
            var participant = stanza.getattr("participant");
            var recipient = stanza.getattr("recipient");

            if (string.IsNullOrEmpty(msgId))
            {
                throw new Boom("Invalid message stanza: missing id attribute", new BoomData(stanza.attrs));
            }
            if (string.IsNullOrEmpty(from))
            {
                throw new Boom("Invalid message stanza: missing from attribute", new BoomData(stanza.attrs));
            }

            var addressing = AddressingContext.Extract(stanza);

            bool IsMe(string jid) => AreJidsSameUser(jid, meId);
            bool IsMeLid(string jid) => !string.IsNullOrEmpty(meLid) && AreJidsSameUser(jid, meLid);

            // Meta AI replies come from the bot's own @bot jid
            if (IsJidUser(from) || IsLidUser(from) || IsHostedLidUser(from) || IsHostedPnUser(from) || IsJidMetaAI(from))
            {
                if (!string.IsNullOrWhiteSpace(recipient) && !recipient.EndsWith("@bot"))
                {
                    if (!IsMe(from) && !IsMeLid(from))
                    {
                        throw new Boom("recipient present, but msg not from me", Events.DisconnectReason.MissMatch);
                    }
                    fromMe = true;
                    chatId = recipient;
                }
                else
                {
                    // peer-routed self stanzas (history sync, app-state sync) have no recipient but are still from us
                    if (IsMe(from) || IsMeLid(from))
                    {
                        fromMe = true;
                    }
                    chatId = from;
                }
                msgType = "chat";
                author = from;
            }
            else if (IsJidGroup(from))
            {
                if (string.IsNullOrEmpty(participant))
                {
                    throw new Boom("No participant in group message", Events.DisconnectReason.MissMatch);
                }

                if (IsMe(participant) || IsMeLid(participant))
                {
                    fromMe = true;
                }
                msgType = "group";
                author = participant;
                chatId = from;
            }
            else if (IsBroadcast(from))
            {
                if (string.IsNullOrEmpty(participant))
                {
                    throw new Boom("No participant in group message", Events.DisconnectReason.MissMatch);
                }

                var isParticipantMe = IsMe(participant) || IsMeLid(participant);
                if (IsJidStatusBroadcast(from))
                {
                    msgType = isParticipantMe ? "direct_peer_status" : "other_status";
                }
                else
                {
                    msgType = isParticipantMe ? "peer_broadcast" : "other_broadcast";
                }

                fromMe = isParticipantMe;
                chatId = from;
                author = participant;
            }
            else if (IsJidNewsletter(from))
            {
                msgType = "newsletter";
                chatId = from;
                author = from;
                if (IsMe(from) || IsMeLid(from))
                {
                    fromMe = true;
                }
            }
            else
            {
                throw new Boom("Unknown message type", new BoomData(stanza.attrs));
            }

            var isGroupChat = IsJidGroup(chatId);
            var isBroadcastChat = IsBroadcast(chatId);
            var notify = stanza.getattr("notify");

            var key = new MessageKey()
            {
                RemoteJid = chatId,
                Id = msgId,
                FromMe = fromMe,
                Participant = participant ?? "",
                AddressingMode = addressing.AddressingMode,
                RemoteJidAlt = !isGroupChat && !isBroadcastChat ? addressing.SenderAlt : null,
                RemoteJidUsername = !isGroupChat ? (stanza.getattr("peer_recipient_username") ?? stanza.getattr("recipient_username")) : null,
                ParticipantAlt = isGroupChat || isBroadcastChat ? addressing.SenderAlt : null,
                ParticipantUsername = !string.IsNullOrEmpty(participant) ? stanza.getattr("participant_username") : null,
                ServerId = msgType == "newsletter" ? stanza.getattr("server_id") : null,
            };

            var fullMessage = new WebMessageInfo()
            {
                Key = key,
                PushName = notify ?? "",
                Broadcast = IsBroadcast(from)
            };
            // like decodeMessageNode: the stanza time is known even when the payload cannot be decrypted (the age checks of the retry path need it)
            if (ulong.TryParse(stanza.getattr("t"), out var stanzaTime))
            {
                fullMessage.MessageTimestamp = stanzaTime;
            }

            if (fromMe)
            {
                fullMessage.Status = WebMessageInfo.Types.Status.ServerAck;
            }

            return new MessageDecryptor(repository)
            {
                Stanza = stanza,
                Msg = fullMessage,
                Author = author,
                Category = stanza.getattr("category") ?? "",
                Sender = msgType == "chat" ? author : chatId,
                Logger = logger,
                StatusKind = GetStatusKind(stanza, from),
                IsGroupStatus = IsGroupStatusStanza(stanza),
                StatusSessionMode = statusSessionMode,
                MsgType = msgType,
            };
        }

        /// <summary>Baileys <c>statusKind</c> of a decoded stanza: <c>personal</c> for status@broadcast, <c>group</c> / <c>channel</c> for a <c>&lt;status&gt;</c> stanza of a group / newsletter.</summary>
        internal static string? GetStatusKind(BinaryNode stanza, string from)
        {
            if (IsJidStatusBroadcast(from)) return StatusKinds.Personal;
            if (stanza.tag != "status") return null;
            if (IsJidGroup(from)) return StatusKinds.Group;
            if (IsJidNewsletter(from)) return StatusKinds.Channel;
            return null;
        }

        /// <summary>
        /// Baileys <c>isGroupStatusStanza</c>: the stanza itself marks a group status (a <c>&lt;status&gt;</c> stanza from a group, or
        /// <c>&lt;meta is_group_status="true"&gt;</c>). WA Web uses this stanza-level flag to pick the <c>status</c> delivery receipt class.
        /// </summary>
        public static bool IsGroupStatusStanza(BinaryNode node)
        {
            var from = node.getattr("from");
            if (string.IsNullOrEmpty(from) || !IsJidGroup(from)) return false;
            return node.tag == "status" || GetBinaryNodeChild(node, "meta")?.getattr("is_group_status") == "true";
        }

        /// <summary>
        /// Baileys <c>getStatusSessionScope</c>: <see cref="SessionScope.Status"/> when the stanza is a status (status@broadcast, or a group
        /// <c>&lt;status&gt;</c> whose <c>&lt;meta session_scope="status"&gt;</c> says so) and the mode allows it. A group status requires
        /// explicit scope metadata even in forced mode (3).
        /// </summary>
        public static SessionScope GetStatusSessionScope(BinaryNode stanza, int mode = 1)
        {
            var from = stanza.getattr("from");
            if (string.IsNullOrEmpty(from)) return SessionScope.Default;
            var scope = GetBinaryNodeChild(stanza, "meta")?.getattr("session_scope");
            var statusContext = IsJidStatusBroadcast(from) || (stanza.tag == "status" && IsJidGroup(from) && scope == "status");
            return statusContext && (mode == 3 || (mode != 0 && scope == "status")) ? SessionScope.Status : SessionScope.Default;
        }

    }
}
