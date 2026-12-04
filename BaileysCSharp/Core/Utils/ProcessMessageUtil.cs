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
        }


        internal static async Task ProcessMessage(WebMessageInfo message, bool shouldProcessHistoryMsg, AuthenticationCreds? creds, ISignalKeyStoreWithTransaction keyStore, ISocketStateReader store, EventEmitter ev, DefaultLogger? logger = null, SignalRepository? repository = null)
        {
            var meId = creds.Me.ID;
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

                                var data = await HistoryUtil.DownloadAndProcessHistorySyncNotification(histNotification, logger);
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
                        ev.Emit(EmitType.Update, [MessageUpdate.FromRevoke(message, protocolMsg)]);
                        //TODO: check this
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.EphemeralSetting:
                        chat.EphemeralSettingTimestamp = message.MessageTimestamp;
                        chat.EphemeralExpiration = protocolMsg.EphemeralExpiration;
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.PeerDataOperationRequestMessage:
                        var response = protocolMsg.PeerDataOperationRequestResponseMessage;
                        if (response != null)
                        {
                            var peerDataOperationResult = response.PeerDataOperationResult;
                            foreach (var result in peerDataOperationResult)
                            {
                                var retryResponse = result.PlaceholderMessageResendResponse;
                                if (retryResponse != null)
                                {
                                    var webMessageInfo = WebMessageInfo.Parser.ParseFrom(retryResponse.WebMessageInfoBytes);
                                    ev.Emit(EmitType.Update, new MessageEventModel(MessageEventType.Update, webMessageInfo));
                                }
                            }
                        }
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.MessageEdit:
                        var editedResponse = protocolMsg.EditedMessage;
                        break;
                    case Message.Types.ProtocolMessage.Types.Type.LidMigrationMappingSync:
                        {
                            var payload = LIDMigrationMappingSyncPayload.Parser.ParseFrom(protocolMsg.LidMigrationMappingSyncMessage.EncodedMappingPayload);
                            logger?.Debug(new { count = payload.PnToLidMappings.Count, payload.ChatDbMigrationTimestamp }, "got lid mappings and chat db migration timestamp");
                            var pairs = payload.PnToLidMappings
                                .Select(m => new LidMapping($"{m.Pn}@s.whatsapp.net", $"{(m.LatestLid != 0 ? m.LatestLid : m.AssignedLid)}@lid"))
                                .ToList();
                            if (repository != null && pairs.Count > 0)
                            {
                                try
                                {
                                    await repository.LidMapping.StoreLidPnMappingsAsync(pairs).ConfigureAwait(false);
                                    foreach (var pair in pairs)
                                    {
                                        await repository.MigrateSessionAsync(pair.Pn, pair.Lid).ConfigureAwait(false);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    logger?.Warn(new { ex.Message }, "failed to store LID migration mappings");
                                }
                            }
                        }
                        break;
                            

                }
            }
            else if (content?.ReactionMessage != null)
            {
                ev.Emit(EmitType.Reaction, new MessageReactionModel(content.ReactionMessage, content.ReactionMessage.Key));
            }
            else if (message.HasMessageStubType)
            {
                var jid = message.Key.RemoteJid;
                var participants = new List<string>();

                var emitParticipantsUpdate = new Action<string>(action =>
                {
                    ev.Emit(EmitType.Update, new GroupParticipantUpdateModel(jid, message.Participant, action));
                });
                var emitGroupUpdate = new Action<GroupMetadataModel>(update =>
                {
                    ev.Emit(EmitType.Update, update);
                });

                var participantsIncludesMe = new Func<bool>(() =>
                {
                    return participants.Any(x => JidUtils.AreJidsSameUser(meId, x));
                });

                switch (message.MessageStubType)
                {
                    case WebMessageInfo.Types.StubType.GroupParticipantLeave:
                    case WebMessageInfo.Types.StubType.GroupParticipantRemove:
                        emitParticipantsUpdate("remove");
                        if (participantsIncludesMe())
                        {
                            chat.ReadOnly = true;
                        }
                        break;
                    case WebMessageInfo.Types.StubType.GroupParticipantAdd:
                    case WebMessageInfo.Types.StubType.GroupParticipantInvite:
                    case WebMessageInfo.Types.StubType.GroupParticipantAddRequestJoin:
                        participants = message.MessageStubParameters.ToList();
                        if (participantsIncludesMe())
                        {
                            chat.ReadOnly = true;
                        }
                        emitParticipantsUpdate("add");
                        break;
                    case WebMessageInfo.Types.StubType.GroupParticipantDemote:
                        emitParticipantsUpdate("demote");
                        break;
                    case WebMessageInfo.Types.StubType.GroupParticipantPromote:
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
                    default:
                        break;
                }
            }
            else if (content?.PollUpdateMessage != null)
            {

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
                || (Constants.REAL_MSG_REQ_ME_STUB_TYPES.Contains(message.MessageStubType) & message.MessageStubParameters.Any(x => JidUtils.AreJidsSameUser(meId, x)))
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
                msgKey.Participant = msgKey.Participant ?? msgKey.RemoteJid;
            }
        }



    }
}
