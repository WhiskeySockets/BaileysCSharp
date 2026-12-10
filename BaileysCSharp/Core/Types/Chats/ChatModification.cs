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

namespace BaileysCSharp.Core.Types.Chats
{
    /// <summary>
    /// Baileys <c>{ groupHistoryToggle }</c> modification (group only): whether recent messages are shared by default when adding members. It is the
    /// <c>group_history_toggle</c> app state action (WAWebGroupHistoryToggleSync).
    /// </summary>
    public class GroupHistoryToggleChatModification : ChatModification
    {
        public bool GroupHistoryToggle { get; set; }
    }

    /// <summary>The <c>group_history_toggle</c> app state action: index name and the <c>GroupHistoryToggleMode</c> values.</summary>
    public static class GroupHistoryToggleIndex
    {
        /// <summary>App state index name, <c>WAWebSyncdConst.Actions.GroupHistoryToggle</c>.</summary>
        public const string Action = "group_history_toggle";
    }
}
