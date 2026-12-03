using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending.Interfaces;

namespace BaileysCSharp.Core.Types.Sending.Media
{
    public class MediaGenerationOptions : IMediaGenerationOptions
    {
        public DefaultLogger Logger { get; set; }
        public string? MediaTypeOveride { get; set; }
        public Func<MemoryStream, MediaUploadOptions, Task<MediaUploadResult>> Upload { get; set; }
        public ulong? MediaUploadTimeoutMs { get; set; }
        public string? BackgroundColor { get; set; }
        public ulong? Font { get; set; }
    }
}
