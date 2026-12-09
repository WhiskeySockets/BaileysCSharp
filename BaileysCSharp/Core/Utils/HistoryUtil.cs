using Proto;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using static Proto.Message.Types;

namespace BaileysCSharp.Core.Utils
{
    public class HistoryUtil
    {
        public static HistorySyncNotification GetHistoryMsg(Message message)
        {
            var normalizedContent = message != null ? MessageUtil.NormalizeMessageContent(message) : null;
            var anyHistoryMsg = normalizedContent?.ProtocolMessage?.HistorySyncNotification;
            return anyHistoryMsg;

        }


        public static async Task<MessageHistoryModel> DownloadAndProcessHistorySyncNotification(Message.Types.HistorySyncNotification msg, ILogger? logger = null, string? host = null, HttpClient? client = null)
        {
            var historyMsg = await GetHistorySync(msg, host, client).ConfigureAwait(false);
            return ProcessHistoryMessage(historyMsg, logger);
        }

        internal static MessageHistoryModel ProcessHistoryMessage(HistorySync item, ILogger? logger = null)
        {
            List<WebMessageInfo> messages = new List<WebMessageInfo>();
            List<ContactModel> contacts = new List<ContactModel>();
            List<ChatModel> chats = new List<ChatModel>();
            var lidPnMappings = new List<LidMapping>();

            logger?.Trace(new { progress = item.Progress }, "processing history of type " + item.SyncType);

            foreach (var m in item.PhoneNumberToLidMappings)
            {
                if (!string.IsNullOrEmpty(m.LidJid) && !string.IsNullOrEmpty(m.PnJid))
                {
                    lidPnMappings.Add(new LidMapping(m.PnJid, m.LidJid));
                }
            }

            switch (item.SyncType)
            {
                case HistorySync.Types.HistorySyncType.InitialBootstrap:
                case HistorySync.Types.HistorySyncType.Recent:
                case HistorySync.Types.HistorySyncType.Full:
                case HistorySync.Types.HistorySyncType.OnDemand:

                    foreach (var conv in item.Conversations)
                    {
                        contacts.Add(new ContactModel()
                        {
                            ID = conv.Id,
                            Name = conv.Name,
                        });

                        var chat = chats.FirstOrDefault(x => x.ID == conv.Id) ?? new ChatModel() { ID = conv.Id, Archived = conv.Archived, ConversationTimestamp = conv.ConversationTimestamp, UnreadCount = conv.HasUnreadCount ? conv.UnreadCount : null, ReadOnly = conv.ReadOnly };

                        var msgs = conv.Messages;
                        foreach (var msg in msgs)
                        {
                            var message = msg.Message;
                            messages.Add(message);
                            if (!message.Key.FromMe && message.MessageTimestamp > chat.LastMessageRecvTimestamp)
                            {
                                chat.LastMessageRecvTimestamp = message.MessageTimestamp;
                            }

                            if (message.MessageStubType == WebMessageInfo.Types.StubType.BizPrivacyModeToBsp || message.MessageStubType == WebMessageInfo.Types.StubType.BizPrivacyModeToFb && message.MessageStubParameters.Count > 0)
                            {
                                contacts.Add(new ContactModel()
                                {
                                    //Fix, thank you @viniciusverasdossantos for spotting this
                                    ID = string.IsNullOrWhiteSpace(message.Key.Participant) ? message.Key.RemoteJid : message.Key.Participant,
                                    VerifiedName = message.MessageStubParameters[0]
                                });
                            }
                        }
                        if (JidUtils.IsJidUser(chat.ID) && chat.ReadOnly && chat.Archived)
                        {
                            chat.ReadOnly = false;
                        }
                        if (!chats.Contains(chat))
                        {
                            chats.Add(chat);
                        }
                    }


                    break;


                case HistorySync.Types.HistorySyncType.PushName:
                    foreach (var c in item.Pushnames)
                    {
                        contacts.Add(new ContactModel() { ID = c.Id, Notify = c.Pushname_ });
                    }
                    break;

                default:
                    break;
            }
            return new MessageHistoryModel(contacts, chats, messages, false)
            {
                SyncType = item.SyncType,
                Progress = item.HasProgress ? item.Progress : null,
                PastParticipants = item.PastParticipants.Count > 0 ? item.PastParticipants.ToList() : null,
                LidPnMappings = lidPnMappings,
            };
        }

        /// <summary>Baileys <c>downloadAndProcessHistorySyncNotification</c>: an inline bootstrap payload is inflated directly, otherwise the blob is downloaded.</summary>
        internal static async Task<HistorySync> GetHistorySync(HistorySyncNotification msg, string? host = null, HttpClient? client = null)
        {
            if (msg.HasInitialHistBootstrapInlinePayload && msg.InitialHistBootstrapInlinePayload.Length > 0)
            {
                return HistorySync.Parser.ParseFrom(BufferReader.Inflate(msg.InitialHistBootstrapInlinePayload.ToByteArray()));
            }
            return await DownloadHistory(msg, host, client).ConfigureAwait(false);
        }

        private static async Task<HistorySync> DownloadHistory(HistorySyncNotification msg, string? host, HttpClient? client)
        {
            var stream = await MediaMessageUtil.DownloadContentFromMessage(msg, "md-msg-hist", new MediaDownloadOptions { Host = host }, client);
            var buffer = BufferReader.Inflate(stream);
            var syncData = HistorySync.Parser.ParseFrom(buffer);
            return syncData;
        }

    }
}
