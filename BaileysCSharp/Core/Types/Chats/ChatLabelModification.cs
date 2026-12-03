using LiteDB;
using Proto;
using System.Collections;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Chats
{

    public class ChatLabelAssociationActionBody
    {
        public string LabelID { get; set; }
    }
    public class MessageLabelAssociationActionBody
    {
        public string MessageID { get; set; }
        public string LabelID { get; set; }
    }

    public class LabelAssociationType
    {
        public const string Chat = "label_jid";
        public const string Message = "label_message";
    }

    public class AddChatLabelChatModification : ChatModification
    {
        public ChatLabelAssociationActionBody AddChatLabel { get; set; }
    }

    public class RemoveChatLabelChatModification : ChatModification
    {
        public ChatLabelAssociationActionBody RemoveChatLabel { get; set; }
    }

    public class AddMessageLabelChatModification : ChatModification
    {
        public MessageLabelAssociationActionBody AddMessageLabel { get; set; }
    }
    public class RemoveMessageLabelChatModification : ChatModification
    {
        public MessageLabelAssociationActionBody RemoveMessageLabel { get; set; }
    }
}
