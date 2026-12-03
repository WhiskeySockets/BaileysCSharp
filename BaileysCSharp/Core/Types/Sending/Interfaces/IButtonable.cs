using Proto;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    public interface IButtonable
    {
        public Message.Types.ButtonsMessage.Types.Button?[] Buttons { get; set; }
    }
}
