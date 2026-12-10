using Proto;
using BaileysCSharp.Core.Types.Sending.Interfaces;

namespace BaileysCSharp.Core.Types.Sending.Media
{
    public abstract class AnyMediaMessageContent : AnyMessageContent, IMentionable, IContextable, IEditable, IAssociable
    {
        public ContextInfo? ContextInfo { get; set; }
        public string[] Mentions { get; set; }
        public MessageKey? Edit { get; set; }
        public MessageAssociationOptions? Association { get; set; }
        public MessageKey? AlbumParentKey { get; set; }
        public string Property { get; set; }

        public abstract IMediaMessage ToMediaMessage();


        public abstract Task Process();

    }
}
