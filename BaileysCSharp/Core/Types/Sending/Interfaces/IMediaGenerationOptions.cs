using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Media;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    public interface IMediaGenerationOptions : IMediaUpload
    {
        public DefaultLogger Logger { get; set; }
        public string? MediaTypeOveride { get; set; }

        public Func<Stream, MediaUploadOptions, Task<MediaUploadResult>> Upload { get; set; }

        /// <summary>Baileys <c>getUrlInfo</c>: builds the link preview of an URL found in a text message. Null means no automatic previews.</summary>
        public Func<string, Task<WAUrlInfo?>>? GetUrlInfo { get; set; }
    }
}
