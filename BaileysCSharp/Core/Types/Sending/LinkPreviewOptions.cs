using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Media;

namespace BaileysCSharp.Core.Types.Sending
{
    /// <summary>Baileys <c>URLGenerationOptions</c>.</summary>
    public class LinkPreviewOptions
    {
        /// <summary>Thumbnail width in px (Baileys <c>linkPreviewImageThumbnailWidth</c>, 192).</summary>
        public int ThumbnailWidth { get; set; } = 192;
        /// <summary>Timeout of each fetch (page, image) in ms (Baileys <c>fetchOpts.timeout</c>, 3000).</summary>
        public int FetchTimeoutMs { get; set; } = 3000;
        /// <summary>The page is read up to this many bytes; the Open Graph tags live in the head.</summary>
        public int MaxHtmlBytes { get; set; } = 1024 * 1024;
        /// <summary>Images larger than this are ignored.</summary>
        public int MaxImageBytes { get; set; } = 5 * 1024 * 1024;
        /// <summary>Redirects followed at most (Baileys <c>MAX_PREVIEW_REDIRECTS</c>, 5); one more is an error.</summary>
        public int MaxRedirects { get; set; } = 5;
        /// <summary>Extra request headers. Only the headers of <see cref="LinkPreviewUtil.CrossOriginHeaders"/> are sent to an origin other than the requested one.</summary>
        public Dictionary<string, string>? Headers { get; set; }
        /// <summary>Baileys <c>uploadImage</c>: when set the preview image is uploaded as <c>thumbnail-link</c> (high quality preview).</summary>
        public Func<Stream, MediaUploadOptions, Task<MediaUploadResult>>? UploadImage { get; set; }
        public ILogger? Logger { get; set; }

        /// <summary>DNS resolution of the address check (default: the system resolver). A seam for tests; the check itself cannot be switched off.</summary>
        internal Func<string, CancellationToken, Task<System.Net.IPAddress[]>>? ResolveHost { get; set; }
    }
}
