using Proto;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    [Obsolete("Use ReplyButtonsMessageContent (Baileys replyButtons) or InteractiveMessageContent instead; this only builds a buttons message from raw proto buttons.")]
    public interface IButtonable
    {
        public Message.Types.ButtonsMessage.Types.Button?[] Buttons { get; set; }
    }
}
