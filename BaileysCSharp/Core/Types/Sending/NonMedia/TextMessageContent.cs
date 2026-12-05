using Proto;
using BaileysCSharp.Core.Types.Sending.Interfaces;
using BaileysCSharp.Core.Types.Sending;

namespace BaileysCSharp.Core.Types.Sending.NonMedia
{
    public class TextMessageContent : AnyMessageContent, IMentionable, IContextable, IEditable
    {
        public string Text { get; set; }
        public ContextInfo? ContextInfo { get; set; }
        public string[] Mentions { get; set; }
        public MessageKey? Edit { get; set; }

        /// <summary>Preview to use instead of fetching one (Baileys <c>linkPreview</c>).</summary>
        public WAUrlInfo? LinkPreview { get; set; }

        /// <summary>Send without any link preview, also when <see cref="LinkPreview"/> is null (Baileys <c>linkPreview: null</c>).</summary>
        public bool DisableLinkPreview { get; set; }
    }
}
