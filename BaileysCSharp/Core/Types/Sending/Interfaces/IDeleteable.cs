using Proto;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    public interface IDeleteable
    {
        public MessageKey Delete { get; set; }
    }
}
