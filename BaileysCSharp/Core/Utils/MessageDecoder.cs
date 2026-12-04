using Proto;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Utils
{

    public class MessageDecoder
    {
        /// <summary>
        /// Baileys <c>decodeMessageNode</c>: parses (does not decrypt) a message stanza. Handles PN, LID and hosted chats, groups,
        /// broadcasts and newsletters, and records the stanza's addressing information (<c>addressing_mode</c> and the alternate
        /// PN/LID of the sender) on the message key.
        /// </summary>
        public static MessageDecryptor DecryptMessageNode(BinaryNode stanza, string meId, string? meLid, SignalRepository repository, ILogger logger)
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

            if (IsJidUser(from) || IsLidUser(from) || IsHostedLidUser(from) || IsHostedPnUser(from))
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

                var isParticipantMe = IsMe(participant);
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
            var notify = stanza.getattr("notify");

            var key = new MessageKey()
            {
                RemoteJid = chatId,
                Id = msgId,
                FromMe = fromMe,
                Participant = participant ?? "",
                AddressingMode = addressing.AddressingMode,
                RemoteJidAlt = !isGroupChat ? addressing.SenderAlt : null,
                RemoteJidUsername = !isGroupChat ? (stanza.getattr("peer_recipient_username") ?? stanza.getattr("recipient_username")) : null,
                ParticipantAlt = isGroupChat ? addressing.SenderAlt : null,
                ParticipantUsername = !string.IsNullOrEmpty(participant) ? stanza.getattr("participant_username") : null
            };

            var fullMessage = new WebMessageInfo()
            {
                Key = key,
                PushName = notify ?? "",
                Broadcast = IsBroadcast(from)
            };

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
                Logger = logger
            };
        }

    }
}
