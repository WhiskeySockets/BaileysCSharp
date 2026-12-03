using LiteDB;
using Proto;
using System.Collections;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Chats
{

    public abstract class ChatModification
    {

    }

    public class MinimalMessage
    {
        public MessageKey Key { get; set; }
        public long MessageTimestamp { get; set; }
    }

    public class ArchiveChatModification : ChatModification
    {
        public bool Archive { get; set; }
        public List<MinimalMessage> LastMessages { get; set; }
    }
    public class MuteChatModification : ChatModification
    {
        public long? Mute { get; set; }
    }

    public class PushNameChatModification : ChatModification
    {
        public string PushNameSetting { get; set; }
    }

    public class PinChatModification : ChatModification
    {
        public bool Pin { get; set; }
    }

    //TODO
    public class ClearChatModification : ChatModification
    {
        public List<MinimalMessage> LastMessages { get; set; }
    }

    public class StarMessage
    {
        public string ID { get; set; }
        public bool FromMe { get; set; }
    }

    public class StarChatModification : ChatModification
    {
        public List<StarMessage> Messages { get; set; }
        public bool Star { get; set; }
    }

    public class MarkReadChatModification : ChatModification
    {
        public bool MarkRead { get; set; }
        public List<MinimalMessage> LastMessages { get; set; }
    }

    public class DeleteChatModification : ChatModification
    {
        public bool Delete { get; set; }
        public List<MinimalMessage> LastMessages { get; set; }
    }
}
