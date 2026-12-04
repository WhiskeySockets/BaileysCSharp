using Google.Protobuf;
using LiteDB;
using Proto;
using BaileysCSharp.Core.Types.Chats;

namespace BaileysCSharp.Core.Types.Messages
{

    public class MessageHistoryModel
    {
        public MessageHistoryModel(List<ContactModel> contacts, List<ChatModel> chats, List<WebMessageInfo> messages, bool islatest)
        {
            Contacts = contacts;
            Chats = chats;
            Messages = messages;
            IsLatest = islatest;
        }

        public List<ContactModel> Contacts { get; set; }
        public List<ChatModel> Chats { get; set; }
        public List<WebMessageInfo> Messages { get; set; }
        public bool IsLatest { get; set; }

        // Optional members of Baileys' messaging-history.set; merged by the event buffer, filled in by producers that know them.
        public HistorySync.Types.HistorySyncType? SyncType { get; set; }
        public uint? Progress { get; set; }
        public uint? ChunkOrder { get; set; }
        public string? PeerDataRequestSessionId { get; set; }
        public List<PastParticipants>? PastParticipants { get; set; }
        /// <summary>LID-PN mappings found in the history (applied once the LID mapping store exists, M5).</summary>
        public List<Events.LidMapping>? LidPnMappings { get; set; }
    }
}
