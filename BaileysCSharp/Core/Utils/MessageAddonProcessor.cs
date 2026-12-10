using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Messages;
using Proto;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Baileys <c>processMessageAddon</c> (process-message.ts): decrypts a received addon (poll vote, event response, encrypted reaction or comment,
    /// secret-encrypted edit) with <see cref="MessageAddon"/> and surfaces it through the events applications already handle.
    /// </summary>
    internal static class MessageAddonProcessor
    {
        public static async Task ProcessAsync(WebMessageInfo message, string meId, string? meLid,
            Func<MessageKey, Task<Message?>>? getMessage, MessageSecretStore? messageSecretStore,
            Func<string, Task<string?>>? getPnForLid, Func<string, Task<string?>>? getLidForPn,
            EventEmitter ev, ILogger? logger, MessageEventType upsertType = MessageEventType.Notify)
        {
            var result = await MessageAddon.DecryptAsync(
                new DecryptMessageAddonInput
                {
                    Key = message.Key,
                    Message = message.Message,
                    MessageTimestamp = message.HasMessageTimestamp ? (long)message.MessageTimestamp : null
                },
                new MessageAddonDeps
                {
                    MeId = meId,
                    MeLid = meLid,
                    GetParent = MessageAddon.MakeParentLookup(getMessage),
                    GetStoredParent = messageSecretStore == null ? null : messageSecretStore.GetAsync,
                    GetPnForLid = getPnForLid,
                    GetLidForPn = getLidForPn,
                    Logger = logger
                }).ConfigureAwait(false);

            if (!result.Ok)
            {
                var quiet = result.Reason is MessageAddonFailureReason.ParentMissing or MessageAddonFailureReason.SecretMissing;
                var info = new { key = message.Key, kind = result.Kind, reason = result.Reason, targetKey = result.TargetKey, err = result.Error?.Message };
                if (quiet) logger?.Debug(info, "could not decrypt message addon");
                else logger?.Warn(info, "could not decrypt message addon");
                return;
            }

            var content = MessageUtil.NormalizeMessageContent(message.Message);
            var targetKey = result.TargetKey!;
            switch (result.Kind)
            {
                case MessageAddonKind.PollVote:
                    ev.Emit(BaileysEvents.MessagesUpdate, new List<MessageUpdate>
                    {
                        new()
                        {
                            Key = targetKey,
                            Update = new MessageUpdateModel
                            {
                                PollUpdates = [new PollUpdate
                                {
                                    PollUpdateMessageKey = message.Key,
                                    Vote = result.PollVote,
                                    SenderTimestampMs = content?.PollUpdateMessage?.SenderTimestampMs ?? 0,
                                }]
                            }
                        }
                    });
                    break;
                case MessageAddonKind.EventResponse:
                    ev.Emit(BaileysEvents.MessagesUpdate, new List<MessageUpdate>
                    {
                        new()
                        {
                            Key = targetKey,
                            Update = new MessageUpdateModel
                            {
                                EventResponses = [new EventResponse
                                {
                                    EventResponseMessageKey = message.Key,
                                    TimestampMs = result.EventResponse!.TimestampMs,
                                    EventResponseMessage = result.EventResponse,
                                }]
                            }
                        }
                    });
                    break;
                case MessageAddonKind.EncReaction:
                    // like a plain reaction the decrypted one points at its target; the reaction's own key says who reacted
                    var reaction = result.Reaction!.Clone();
                    reaction.Key = targetKey;
                    ev.Emit(EmitType.Reaction, new MessageReactionModel(reaction, targetKey) { ReactionKey = message.Key });
                    break;
                case MessageAddonKind.EventEdit:
                case MessageAddonKind.MessageEdit:
                case MessageAddonKind.PollEdit:
                    var edit = result.Message!.ProtocolMessage;
                    if (edit?.EditedMessage == null)
                    {
                        logger?.Warn(new { key = message.Key, kind = result.Kind }, "decrypted edit carries no edited message");
                        break;
                    }

                    var editedKey = message.Key.CloneWithExtras();
                    editedKey.Id = targetKey.Id;
                    ev.Emit(BaileysEvents.MessagesUpdate, new List<MessageUpdate>
                    {
                        new()
                        {
                            Key = editedKey,
                            Update = new MessageUpdateModel
                            {
                                Message = new Message { EditedMessage = new Message.Types.FutureProofMessage { Message = edit.EditedMessage } },
                                MessageTimestamp = edit.HasTimestampMs ? (ulong)(edit.TimestampMs / 1000) : message.MessageTimestamp,
                            }
                        }
                    });
                    break;
                case MessageAddonKind.EncComment:
                    var comment = message.Clone();
                    comment.Key = message.Key.CloneWithExtras();
                    comment.Message = result.Message;
                    comment.CommentMetadata = new CommentMetadata { CommentParentKey = targetKey };
                    // a comment's own secret is inside the encrypted payload, so the envelope did not carry it
                    messageSecretStore?.RememberMessages([comment]);
                    ev.Emit(BaileysEvents.MessagesUpsert, new MessageEventModel(upsertType, comment));
                    break;
                default:
                    // poll add-option payloads have no field in the bundled WAProto yet; callers can still decrypt them with MessageAddon.DecryptAsync
                    logger?.Debug(new { key = message.Key, kind = result.Kind }, "decrypted message addon has no event mapping");
                    break;
            }
        }
    }
}
