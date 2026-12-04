using Google.Protobuf;
using LiteDB;
using Proto;

namespace BaileysCSharp.Core.Types.Messages
{
    public enum MessageEventType
    {
        Append = 1,
        Notify = 2,
        Delete = 3,
        Update = 4,
    }

    public interface IEventManage
    {
        bool CanMerge(IEventManage eventManage);
        void Merge(IEventManage eventManage);
    }

    public class MessageEventModel : IEventManage
    {
        public MessageEventModel(MessageEventType type, params WebMessageInfo[] messages)
        {
            Type = type;
            Messages = messages;
        }

        public MessageEventType Type { get; set; }
        public WebMessageInfo[] Messages { get; set; }

        /// <summary>Set when the messages were received from the phone due to it being unavailable (Baileys <c>requestId</c>).</summary>
        public string? RequestId { get; set; }

        public bool CanMerge(IEventManage eventManage)
        {
            if (eventManage == null)
                return false;
            if (eventManage is MessageEventModel newEvent)
            {
                if (newEvent.Type == Type)
                    return true;
                return false;
            }
            return true;
        }

        public void Merge(IEventManage eventManage)
        {
            if (eventManage is MessageEventModel newEvent)
            {
                Messages = Messages.Concat(newEvent.Messages).ToArray();
            }
        }
    }
}
