using Proto;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    public interface IEditable
    {
        public MessageKey? Edit { get; set; }
    }
}
