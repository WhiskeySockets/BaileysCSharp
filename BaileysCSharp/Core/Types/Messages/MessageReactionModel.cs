using Google.Protobuf;
using LiteDB;
using Proto;

namespace BaileysCSharp.Core.Types.Messages
{

    public class MessageReactionModel
    {
        public MessageReactionModel(Message.Types.ReactionMessage reactionMessage, MessageKey key)
        {
            ReactionMessage = reactionMessage;
            Key = key;
        }

        public Message.Types.ReactionMessage ReactionMessage { get; }
        public MessageKey Key { get; }
    }
}
