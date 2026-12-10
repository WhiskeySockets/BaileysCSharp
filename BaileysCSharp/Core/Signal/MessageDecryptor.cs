using BaileysCSharp.Core.Utils;
using Proto;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.JidUtils;
using System.Text;

namespace BaileysCSharp.Core.Signal
{

    public class MessageDecryptor
    {
        public MessageDecryptor(SignalRepository repository)
        {
            Repository = repository;
        }

        public BinaryNode Stanza { get; set; }
        public WebMessageInfo Msg { get; set; }
        public string Category { get; set; }
        public string Author { get; set; }
        public string Sender { get; set; }
        public SignalRepository Repository { get; }
        public BaileysCSharp.Core.Logging.ILogger? Logger { get; set; }

        /// <summary>Baileys <c>WAMessage.statusKind</c> (<see cref="StatusKinds"/>): set for statuses, null for ordinary messages. A decrypted <c>groupStatusMessageV2</c> in a group also makes it <c>group</c>.</summary>
        public string? StatusKind { get; set; }

        /// <summary>Baileys <c>WAMessage.isGroupStatus</c>: the stanza (or the decrypted content) marks a group status.</summary>
        public bool IsGroupStatus { get; set; }

        /// <summary>Baileys <c>getStatusSessionMode</c> (default 1).</summary>
        public int StatusSessionMode { get; set; } = 1;

        /// <summary>Baileys <c>msgType</c> of the decoded stanza (<c>chat</c>, <c>group</c>, <c>other_status</c>, ...).</summary>
        public string MsgType { get; set; } = "";

        /// <summary>The ratchet this stanza decrypts with (Baileys <c>getStatusSessionScope</c>).</summary>
        public SessionScope SessionScope => MessageDecoder.GetStatusSessionScope(Stanza, StatusSessionMode);

        /// <summary>
        /// Baileys <c>unwrapDeviceSentMessage</c>: the message inside a <c>deviceSentMessage</c>. The sending device can put message-level
        /// context beside the wrapper; it is merged into the inner message's context (inner values win) so linked devices keep e.g. the
        /// <c>messageSecret</c>.
        /// </summary>
        public static Message UnwrapDeviceSentMessage(Message msg)
        {
            var inner = msg.DeviceSentMessage?.Message;
            if (inner == null) return msg;

            var outer = msg.MessageContextInfo;
            if (outer == null) return inner;

            var merged = outer.Clone();
            var innerContext = inner.MessageContextInfo;
            if (innerContext != null)
            {
                foreach (var field in MessageContextInfo.Descriptor.Fields.InFieldNumberOrder())
                {
                    if (field.IsRepeated) continue;
                    if (field.Accessor.HasValue(innerContext))
                    {
                        field.Accessor.SetValue(merged, field.Accessor.GetValue(innerContext));
                    }
                }
                // an absent repeated field decodes empty: only a non-empty inner list replaces the outer one
                if (innerContext.ThreadId.Count > 0)
                {
                    merged.ThreadId.Clear();
                    merged.ThreadId.AddRange(innerContext.ThreadId);
                }
            }

            inner.MessageContextInfo = merged;
            return inner;
        }

        /// <summary>Baileys <c>hasGroupStatusWrapper</c>.</summary>
        internal static bool HasGroupStatusWrapper(Message? message)
            => message?.GroupStatusMessageV2?.Message != null || message?.GroupStatusMessage?.Message != null;

        /// <summary>Baileys <c>getDecryptionJid</c>: LID senders decrypt as they are, a PN sender with a known LID decrypts as that LID.</summary>
        public static async Task<string> GetDecryptionJidAsync(string sender, SignalRepository repository)
        {
            if (IsLidUser(sender) || IsHostedLidUser(sender))
            {
                return sender;
            }

            var mapped = await repository.LidMapping.GetLidForPnAsync(sender).ConfigureAwait(false);
            return mapped ?? sender;
        }

        /// <summary>
        /// Baileys <c>storeMappingFromEnvelope</c>: when a PN sender's stanza names its LID (<c>sender_lid</c>/<c>participant_lid</c>) and the
        /// mapping was not known (the message is decrypted with the PN address), the pair is stored and the PN sessions move to the LID.
        /// Failures are logged, never thrown.
        /// </summary>
        public static async Task StoreMappingFromEnvelopeAsync(BinaryNode stanza, string sender, SignalRepository repository, string decryptionJid, BaileysCSharp.Core.Logging.ILogger? logger)
        {
            var senderAlt = AddressingContext.Extract(stanza).SenderAlt;
            if (senderAlt != null && IsLidUser(senderAlt) && IsJidUser(sender) && decryptionJid == sender)
            {
                try
                {
                    // look up, store and migrate as one step per alt jid, so parallel stanzas of one sender migrate once
                    await repository.LidMigrationLocks.RunAsync($"lid-migration:{senderAlt}", async () =>
                    {
                        await repository.LidMapping.StoreLidPnMappingsAsync([new Events.LidMapping(sender, senderAlt)]).ConfigureAwait(false);
                        await repository.MigrateSessionAsync(sender, senderAlt).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    logger?.Debug(new { sender, senderAlt }, "Stored LID mapping from envelope");
                }
                catch (Exception ex)
                {
                    logger?.Warn(new { sender, senderAlt, ex.Message }, "Failed to store LID mapping");
                }
            }
        }

        public async Task DecryptAsync()
        {
            int decryptables = 0;
            try
            {
                if (Stanza.content is BinaryNode[] nodes)
                {
                    foreach (var node in nodes)
                    {
                        if (node.tag == "verified_name" && node.content is byte[] bytes)
                        {
                            var cert = VerifiedNameCertificate.Parser.ParseFrom(bytes);
                            var details = VerifiedNameCertificate.Types.Details.Parser.ParseFrom(cert.Details);
                            Msg.VerifiedBizName = details.VerifiedName;
                        }

                        if (node.tag != "enc" && node.tag != "plaintext")
                            continue;

                        // group direct sends (history bundles) carry an empty skmsg <enc> next to the pairwise one
                        if (node.tag == "enc" && node.getattr("type") == "skmsg" && node.getattr("mediatype") == "group_history" && node.content is not byte[] { Length: > 0 })
                        {
                            continue;
                        }

                        if (node.content is byte[] buffer)
                        {
                            decryptables += 1;
                            byte[] msgBuffer = default;
                            var e2eType = node.getattr("type") ?? node.tag ?? "none";

                            var decryptionJid = Author;
                            if (node.tag != "plaintext")
                            {
                                decryptionJid = await GetDecryptionJidAsync(Author, Repository).ConfigureAwait(false);
                                await StoreMappingFromEnvelopeAsync(Stanza, Author, Repository, decryptionJid, Logger).ConfigureAwait(false);
                            }

                            switch (e2eType)
                            {
                                case "skmsg":
                                    msgBuffer = await Repository.DecryptGroupMessageAsync(Sender, Author, buffer).ConfigureAwait(false);
                                    break;
                                case "pkmsg":
                                case "msg":
                                    msgBuffer = await Repository.DecryptMessageAsync(decryptionJid, e2eType, buffer, SessionScope).ConfigureAwait(false);
                                    break;
                                default:
                                case "plaintext":
                                    msgBuffer = buffer;
                                    break;
                            }

                            var msg = Message.Parser.ParseFrom(node.tag == "plaintext" ? msgBuffer : msgBuffer.UnpadRandomMax16());
                            msg = UnwrapDeviceSentMessage(msg);
                            if (msg.GroupStatusMessageV2?.Message != null && IsJidGroup(Msg.Key?.RemoteJid ?? ""))
                            {
                                StatusKind = StatusKinds.Group;
                            }
                            if (msg.SenderKeyDistributionMessage != null)
                            {
                                await Repository.ProcessSenderKeyDistributionMessageAsync(Author, msg.SenderKeyDistributionMessage).ConfigureAwait(false);
                            }
                            Msg.MessageTimestamp = Stanza.getattr("t").ToUInt64();
                            Msg.Message = msg;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Msg.MessageStubType = WebMessageInfo.Types.StubType.Ciphertext;
                Msg.MessageStubParameters.Add($"{ex.GetType().Name} - {ex.Message}");

            }
            if (MsgType == "group" && HasGroupStatusWrapper(Msg.Message))
            {
                IsGroupStatus = true;
            }
            if (decryptables == 0)
            {
                Msg.MessageStubType = WebMessageInfo.Types.StubType.Ciphertext;
                Msg.MessageStubParameters.Add("Message absent from node");
            }
        }
    }
}
