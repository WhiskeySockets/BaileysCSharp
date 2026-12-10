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
        /// <summary>Baileys <c>reaction.key</c>: the key of the reaction message itself (who reacted), set for reactions this library decrypts from an <c>encReactionMessage</c>. <see cref="Key"/> is the reacted-to message.</summary>
        public MessageKey? ReactionKey { get; init; }
    }
}
