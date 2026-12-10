using Proto;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    /// <summary>Baileys <c>AssociableMessage</c> and <c>albumParentKey</c>: content that can be linked to a previously sent message.</summary>
    public interface IAssociable
    {
        /// <summary>Link this message to a previously sent message (an album parent, the poll of an image poll option, the original of an HD copy, ...).</summary>
        MessageAssociationOptions? Association { get; set; }

        /// <summary>Key of the parent album message to associate this media with. Use <see cref="Association"/> with <c>MEDIA_ALBUM</c> instead; setting both throws.</summary>
        MessageKey? AlbumParentKey { get; set; }
    }
}
