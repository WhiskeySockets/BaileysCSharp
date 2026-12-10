using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Utils;
using LiteDB;
using Proto;
using System.Collections;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Chats
{

    public class ChatModel : IMayHaveID
    {
        public ChatModel()
        {

        }

        [BsonId]
        public string ID { get; set; }
        public ulong ConversationTimestamp { get; set; }
        public ulong LastMessageRecvTimestamp { get; set; }
        /// <summary>Baileys <c>unreadCount</c>: null = not part of this update / unknown; 0 = read; negative = marked unread; in <c>chats.update</c> a positive value is a delta, in <c>chats.upsert</c> / history it is absolute.</summary>
        public long? UnreadCount { get; set; }
        public bool ReadOnly { get; set; }
        public bool Archived { get; set; }

        public ulong EphemeralSettingTimestamp { get; set; }
        public ulong EphemeralExpiration { get; set; }
        public string Name { get; set; }

        public byte[] TcToken { get; set; }
        public long MuteEndTime { get; set; }
        public long Pinned { get; internal set; }

        /// <summary>Baileys <c>groupHistoryToggle</c> (groups only): whether recent messages are shared by default when adding members (<c>group_history_toggle</c> app state). Null = unknown.</summary>
        public bool? GroupHistoryToggle { get; set; }

        public bool IsGroup
        {
            get
            {
                return JidUtils.IsJidGroup(ID);
            }
        }

        public string GetID()
        {
            return ID;
        }

        public override string ToString()
        {
            return $"{ID} - {Name}";
        }
    }
}
