using Proto;

namespace BaileysCSharp.Core.Types.Sending
{
    /// <summary>Baileys <c>WAUrlInfo</c>: everything needed to render a link preview on an extended text message.</summary>
    public class WAUrlInfo
    {
        /// <summary>Baileys <c>canonical-url</c>.</summary>
        public string? CanonicalUrl { get; set; }
        /// <summary>Baileys <c>matched-text</c>: the URL as it appears in the text.</summary>
        public string? MatchedText { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? OriginalThumbnailUrl { get; set; }
        public byte[]? JpegThumbnail { get; set; }
        /// <summary>Uploaded thumbnail (only with <c>GenerateHighQualityLinkPreview</c>): carries the direct path, media key and hashes.</summary>
        public Message.Types.ImageMessage? HighQualityThumbnail { get; set; }
    }
}
