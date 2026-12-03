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
    }
}
