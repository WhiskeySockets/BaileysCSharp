using Proto;
using BaileysCSharp.Core.Types.Sending.Interfaces;

namespace BaileysCSharp.Core.Types.Sending.NonMedia
{
    public class DeleteMessageContent : AnyMessageContent, IDeleteable
    {
        public MessageKey? Delete { get; set; }
    }
}
