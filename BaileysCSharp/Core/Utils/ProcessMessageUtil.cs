using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using Proto;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static Proto.Message.Types;

namespace BaileysCSharp.Core.Utils
{
    public class ProcessMessageUtil
    {
        /// <summary>
        /// Baileys <c>process-message.ts</c> placeholder resend handling: decodes the message the phone sent back and, when the original message's
        /// metadata was cached (LID details, timestamps, push name, ...), applies the recovered content and timestamp onto it. The cache entry is
        /// consumed, which also resolves a request that is still waiting to be sent.
        /// </summary>
        internal static WebMessageInfo PlaceholderResendResponse(byte[] webMessageInfoBytes, PlaceholderResendCache? cache)
        {
            var webMessageInfo = WebMessageInfo.Parser.ParseFrom(webMessageInfoBytes);
            var msgId = webMessageInfo.Key?.Id;

            WebMessageInfo? cachedData = null;
            if (!string.IsNullOrEmpty(msgId) && cache != null)
            {
                cache.TryGet(msgId, out cachedData);
                cache.Remove(msgId);
            }

            if (cachedData == null)
            {
                return webMessageInfo;
            }

            // apply the decoded message content onto the cached metadata (preserves LID etc.)
            var finalMsg = cachedData.Clone();
            if (cachedData.Key != null) finalMsg.Key = cachedData.Key.CloneWithExtras();
            finalMsg.Message = webMessageInfo.Message;
            if (webMessageInfo.HasMessageTimestamp)
            {
                finalMsg.MessageTimestamp = webMessageInfo.MessageTimestamp;
            }

            return finalMsg;
        }

        public static void CleanMessage(WebMessageInfo message, string meId)
        {
            message.Key.RemoteJid = JidUtils.JidNormalizedUser(message.Key.RemoteJid);
            var participant = message.Key.Participant != null ? JidUtils.JidNormalizedUser(message.Key.Participant) : null;
            if (participant != null)
            {
                message.Key.Participant = participant;
            }
            else
            {
                message.Key.ClearParticipant();
            }
            var content = MessageUtil.NormalizeMessageContent(message.Message);

            if (content?.ReactionMessage != null)
            {
                NormalizeKey(message, meId, content.ReactionMessage.Key);
            }
            if (content?.PollUpdateMessage != null)
            {
                NormalizeKey(message, meId, content.PollUpdateMessage.PollCreationMessageKey);
            }
            // the other message-secret addons carry their parent key from the sender's perspective too
            var addonTargetKey = content?.EncReactionMessage?.TargetMessageKey
                ?? content?.EncCommentMessage?.TargetMessageKey
                ?? content?.EncEventResponseMessage?.EventCreationMessageKey
                ?? content?.SecretEncryptedMessage?.TargetMessageKey;
            if (addonTargetKey != null)
            {
                NormalizeKey(message, meId, addonTargetKey);
            }
        }


        internal static async Task ProcessMessage(WebMessageInfo message, bool shouldProcessHistoryMsg, AuthenticationCreds? creds, ISignalKeyStoreWithTransaction keyStore, ISocketStateReader store, EventEmitter ev, ILogger? logger = null, SignalRepository? repository = null, PlaceholderResendCache? placeholderResendCache = null, Func<MessageKey, Task<Message?>>? getMessage = null, Func<string>? getMediaHost = null, MessageSecretStore? messageSecretStore = null, MessageEventType upsertType = MessageEventType.Notify)
        {
            var meId = creds.Me.ID;
            Task<string?> GetPnForLid(string lid) => repository != null ? repository.LidMapping.GetPnForLidAsync(lid) : Task.FromResult<string?>(null);
            Task<string?> GetLidForPn(string pn) => repository != null ? repository.LidMapping.GetLidForPnAsync(pn) : Task.FromResult<string?>(null);
            messageSecretStore?.RememberMessages([message]);
            var chat = new ChatModel()
            {
                ID = JidUtils.JidNormalizedUser(GetChatID(message.Key))
            };
            var isRealMessage = IsRealMessage(message, meId);

            if (isRealMessage)
            {
                chat.ConversationTimestamp = message.MessageTimestamp;
                if (ShouldIncrementChatUnread(message))
                {
                    chat.UnreadCount = (chat.UnreadCount ?? 0) + 1;
                }
            }
            var content = MessageUtil.NormalizeMessageContent(message.Message);
            // unarchive chat if it's a real message, or someone reacted to our message
            // and we've the unarchive chats setting on
            if ((isRealMessage || content?.ReactionMessage?.Key?.FromMe == true) && creds.AccountSettings.UnarchiveChats)
            {
                chat.Archived = false;
                chat.ReadOnly = false;
            }

            var protocolMsg = content?.ProtocolMessage;
            if (protocolMsg != null)
            {
                switch (content?.ProtocolMessage.Type)
                {
                    case Message.Types.ProtocolMessage.Types.Type.HistorySyncNotification:
                        {
                            var histNotification = content.ProtocolMessage.HistorySyncNotification;
                            var process = shouldProcessHistoryMsg;
                            var isLatest = creds.ProcessedHistoryMessages.Count == 0;
                            if (process)
                            {

                                if (histNotification.SyncType != Message.Types.HistorySyncType.OnDemand)
                                {
                                    creds.ProcessedHistoryMessages.Add(new ProcessedHistoryMessage()
                                    {
                                        Key = message.Key,
                                        MessageTimestamp = message.MessageTimestamp
                                    });
                                    ev.Emit(EmitType.Update, creds);
                                }

                                var data = await HistoryUtil.DownloadAndProcessHistorySyncNotification(histNotification, logger, getMediaHost?.Invoke());
                                if (data.LidPnMappings?.Count > 0)
                                {
                                    logger?.Debug(new { count = data.LidPnMappings.Count }, "processing LID-PN mappings from history sync");
                                    if (repository != null)
                                    {
                                        try
                                        {
                                            await repository.LidMapping.StoreLidPnMappingsAsync(data.LidPnMappings).ConfigureAwait(false);
                                        }
                                        catch (Exception ex)
                                        {
                                            logger?.Warn(new { ex.Message }, "failed to store LID-PN mappings from history sync");
                                        }
                                    }
                                }
                                messageSecretStore?.RememberMessages(data.Messages);
                                data.IsLatest = histNotification.SyncType != Message.Types.HistorySyncType.OnDemand && isLatest;
                                data.ChunkOrder = histNotification.HasChunkOrder ? histNotification.ChunkOrder : null;
                                data.PeerDataRequestSessionId = histNotification.HasPeerDataRequestSessionId ? histNotification.PeerDataRequestSessionId : null;
                                ev.Emit(EmitType.Set, data);
                            }

                        }
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.AppStateSyncKeyShare:
                        {
                            var newAppStateSyncKeyId = creds.MyAppStateKeyId;
                            var keys = protocolMsg.AppStateSyncKeyShare.Keys;
                            await keyStore.TransactionAsync(async () =>
                            {
                                foreach (var item in keys)
                                {
                                    var id = item.KeyId.KeyId.ToBase64();
                                    await keyStore.SetOneAsync(SignalKeyTypes.AppStateSyncKey, id, item.KeyData);
                                    newAppStateSyncKeyId = id;
                                }
                            }, meId);
                            creds.MyAppStateKeyId = newAppStateSyncKeyId;
                            ev.Emit(EmitType.Update, creds);
                        }
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.Revoke:
                        // WhatsApp Web drops the secret of a revoked message (WAWebDBProcessRevokeMsgs)
                        if (messageSecretStore != null && !string.IsNullOrEmpty(protocolMsg.Key?.Id))
                        {
                            _ = messageSecretStore.ForgetAsync([MessageUpdate.GetRevokedMessageKey(message.Key, protocolMsg.Key, meId, creds.Me?.LID)]);
                        }
                        ev.Emit(EmitType.Update, [MessageUpdate.FromRevoke(message, protocolMsg, meId, creds.Me?.LID)]);
                        //TODO: check this
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.EphemeralSetting:
                        chat.EphemeralSettingTimestamp = message.MessageTimestamp;
                        chat.EphemeralExpiration = protocolMsg.EphemeralExpiration;
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.PeerDataOperationRequestResponseMessage:
                        var response = protocolMsg.PeerDataOperationRequestResponseMessage;
                        if (response != null)
                        {
                            // TODO: IMPLEMENT HISTORY SYNC ETC (sticker uploads etc.), as upstream.
                            foreach (var result in response.PeerDataOperationResult)
                            {
                                var retryResponse = result?.PlaceholderMessageResendResponse;
                                if (retryResponse == null || retryResponse.WebMessageInfoBytes.IsEmpty)
                                {
                                    continue;
                                }

                                try
                                {
                                    var finalMsg = PlaceholderResendResponse(retryResponse.WebMessageInfoBytes.ToByteArray(), placeholderResendCache);
                                    logger?.Debug(new { msgId = finalMsg.Key?.Id, requestId = response.StanzaId }, "received placeholder resend");
                                    messageSecretStore?.RememberMessages([finalMsg]);

                                    ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(MessageEventType.Notify, finalMsg) { RequestId = response.HasStanzaId ? response.StanzaId : null });
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    logger?.Warn(new { ex.Message, stanzaId = response.StanzaId }, "failed to decode placeholder resend response");
                                }
                            }
                        }
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.MessageEdit:
                        var editedResponse = protocolMsg.EditedMessage;
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.GroupMemberLabelChange:
                        {
                            var memberLabel = protocolMsg.MemberLabel;
                            // an empty label means the member removed their tag (WA Web handles any memberLabel)
                            if (memberLabel != null)
                            {
                                ev.Emit(BaileysEvents.GroupMemberTagUpdate, new GroupMemberTagUpdate(
                                    chat.ID,
                                    message.Key.Participant,
                                    message.Key.ParticipantAlt,
                                    memberLabel.Label ?? "",
                                    (long)message.MessageTimestamp));
                            }
                        }
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.LidMigrationMappingSync:
                        // WAWebHandleMsgProcess drops it: client-to-LID migration is no longer supported
                        logger?.Debug(new { msgId = message.Key.Id }, "ignoring LID migration mapping sync, no longer supported");
                        break;
                            

                }
            }
            else if (content?.ReactionMessage != null)
            {
                ev.Emit(EmitType.Reaction, new MessageReactionModel(content.ReactionMessage, content.ReactionMessage.Key) { ReactionKey = message.Key });
            }
            else if (MessageAddon.GetKind(content) != null)
            {
                await MessageAddonProcessor.ProcessAsync(message, meId, creds.Me?.LID, getMessage, messageSecretStore, GetPnForLid, GetLidForPn, ev, logger, upsertType).ConfigureAwait(false);
            }
            else if (message.HasMessageStubType)
            {
                var jid = message.Key.RemoteJid;
                var participants = new List<GroupParticipantModel>();
                var author = message.Key.Participant ?? message.Participant;

                var emitParticipantsUpdate = new Action<string>(action =>
                {
                    ev.Emit(EmitType.Update, new GroupParticipantUpdateModel(jid, author, action)
                    {
                        AuthorPn = message.Key.ParticipantAlt,
                        AuthorUsername = message.Key.ParticipantUsername,
                        Participants = participants,
                    });
                });
                var emitGroupUpdate = new Action<GroupMetadataModel>(update =>
                {
                    update.Author = author;
                    update.AuthorPn = message.Key.ParticipantAlt;
                    update.AuthorUsername = message.Key.ParticipantUsername;
                    ev.Emit(EmitType.Update, update);
                });

                var participantsIncludesMe = new Func<bool>(() =>
                {
                    return participants.Any(p => GroupUtils.ParticipantAddresses(p).Any(a => JidUtils.AreJidsSameUser(meId, a) || (creds.Me.LID != null && JidUtils.AreJidsSameUser(creds.Me.LID, a))));
                });
                var readParticipants = new Action(() =>
                {
                    participants = message.MessageStubParameters.Select(GroupUtils.ParseStubParticipant).ToList();
                });

                switch (message.MessageStubType)
                {
                    case WebMessageInfo.Types.StubType.GroupParticipantChangeNumber:
                        readParticipants();
                        emitParticipantsUpdate("modify");
                        break;
                    case WebMessageInfo.Types.StubType.GroupParticipantLeave:
                    case WebMessageInfo.Types.StubType.GroupParticipantRemove:
                        readParticipants();
                        emitParticipantsUpdate("remove");
                        // mark the chat read only if you left the group
                        if (participantsIncludesMe())
                        {
                            chat.ReadOnly = true;
                        }
                        break;
                    case WebMessageInfo.Types.StubType.GroupParticipantAdd:
                    case WebMessageInfo.Types.StubType.GroupParticipantInvite:
                    case WebMessageInfo.Types.StubType.GroupParticipantAddRequestJoin:
                        readParticipants();
                        if (participantsIncludesMe())
                        {
                            chat.ReadOnly = false;
                        }
                        emitParticipantsUpdate("add");
                        break;
                    case WebMessageInfo.Types.StubType.GroupParticipantDemote:
                        readParticipants();
                        emitParticipantsUpdate("demote");
                        break;
                    case WebMessageInfo.Types.StubType.GroupParticipantPromote:
                        readParticipants();
                        emitParticipantsUpdate("promote");
                        break;
                    case WebMessageInfo.Types.StubType.GroupChangeAnnounce:
                        var group = store.GetGroup(jid);
                        if (group != null)
                        {
                            group.Announce = message.MessageStubParameters[0] == "true" || message.MessageStubParameters[0] == "on";
                            emitGroupUpdate(group);
                        }
                        break;
                    case WebMessageInfo.Types.StubType.GroupChangeRestrict:
                        group = store.GetGroup(jid);
                        if (group != null)
                        {
                            group.Restrict = (message.MessageStubParameters[0] == "true" || message.MessageStubParameters[0] == "on");
                            emitGroupUpdate(group);
                        }
                        break;
                    case WebMessageInfo.Types.StubType.GroupChangeSubject:
                        group = store.GetGroup(jid);
                        if (group != null)
                        {
                            chat.Name = message.MessageStubParameters[0];
                            group.Subject = chat.Name;
                            emitGroupUpdate(group);
                        }
                        break;
                    case WebMessageInfo.Types.StubType.GroupChangeInviteLink:
                        group = store.GetGroup(jid);
                        if (group != null)
                        {
                            group.InviteCode = message.MessageStubParameters[0];
                            emitGroupUpdate(group);
                        }
                        break;
                    case WebMessageInfo.Types.StubType.GroupMemberAddMode:
                        group = store.GetGroup(jid);
                        if (group != null)
                        {
                            group.MemberAddMode = message.MessageStubParameters[0] == "all_member_add";
                            emitGroupUpdate(group);
                        }
                        break;
                    case WebMessageInfo.Types.StubType.GroupMembershipJoinApprovalMode:
                        group = store.GetGroup(jid);
                        if (group != null)
                        {
                            group.JoinApprovalMode = (message.MessageStubParameters[0] == "true" || message.MessageStubParameters[0] == "on");
                            emitGroupUpdate(group);
                        }
                        break;
                    case WebMessageInfo.Types.StubType.GroupChangeDescription:
                        group = store.GetGroup(jid);
                        if (group != null && message.MessageStubParameters.Count > 0)
                        {
                            group.Desc = message.MessageStubParameters[0];
                            emitGroupUpdate(group);
                        }
                        break;
                    case WebMessageInfo.Types.StubType.GroupMembershipJoinApprovalRequestNonAdminAdd:
                        if (message.MessageStubParameters.Count >= 2)
                        {
                            var (requestLid, requestPn) = GroupUtils.ParseJoinRequestParticipant(message.MessageStubParameters[0]);
                            ev.Emit(BaileysEvents.GroupJoinRequest, new GroupJoinRequest(
                                jid,
                                author,
                                message.Key.ParticipantAlt,
                                message.Key.ParticipantUsername,
                                requestLid ?? "",
                                requestPn,
                                message.MessageStubParameters[1],
                                message.MessageStubParameters.Count > 2 ? message.MessageStubParameters[2] : ""));
                        }
                        break;
                    default:
                        break;
                }
            }

            ev.Emit(EmitType.Update, chat);
        }

        private static bool ShouldIncrementChatUnread(WebMessageInfo message)
        {
            return (!message.Key.FromMe && message.MessageStubType == WebMessageInfo.Types.StubType.Unknown);
        }

        private static bool IsRealMessage(WebMessageInfo message, string meId)
        {
            var normalizedContent = MessageUtil.NormalizeMessageContent(message.Message);

            var hasSomeContent = MessageUtil.GetContentType(normalizedContent) != null;

            return (normalizedContent != null
                || Constants.REAL_MSG_STUB_TYPES.Contains(message.MessageStubType)
                || (Constants.REAL_MSG_REQ_ME_STUB_TYPES.Contains(message.MessageStubType) & message.MessageStubParameters.Any(x => GroupUtils.ParticipantAddresses(GroupUtils.ParseStubParticipant(x)).Any(a => JidUtils.AreJidsSameUser(meId, a))))
                )
                & hasSomeContent
                & normalizedContent?.ProtocolMessage == null
                & normalizedContent?.ReactionMessage == null
                & normalizedContent?.PollUpdateMessage == null;
        }

        private static string GetChatID(MessageKey key)
        {
            if (JidUtils.IsBroadcast(key.RemoteJid)
                & JidUtils.IsJidStatusBroadcast(key.RemoteJid)
                & !key.FromMe)
            {
                return key.Participant;
            }
            return key.RemoteJid;
        }

        private static void NormalizeKey(WebMessageInfo message, string meId, MessageKey msgKey)
        {
            // if the reaction is from another user
            // we've to correctly map the key to this user's perspective
            if (!message.Key.FromMe)
            {
                // if the sender believed the message being reacted to is not from them
                // we've to correct the key to be from them, or some other participant
                var participant = msgKey.Participant;
                msgKey.FromMe = msgKey.FromMe == false ? JidUtils.AreJidsSameUser(!string.IsNullOrWhiteSpace(participant) ? participant : msgKey.RemoteJid, meId)
                // if the message being reacted to, was from them
                // fromMe automatically becomes false
                : false;
                // set the remoteJid to being the same as the chat the message came from
                msgKey.RemoteJid = message.Key.RemoteJid;
                // set participant of the message
                // (protobuf strings are "" when unset, so fall back to the addon sender's participant)
                if (string.IsNullOrEmpty(msgKey.Participant) && !string.IsNullOrEmpty(message.Key.Participant))
                {
                    msgKey.Participant = message.Key.Participant;
                }
            }
        }



    }
}
