using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Media;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    public interface IMediaGenerationOptions : IMediaUpload
    {
        public DefaultLogger Logger { get; set; }
        public string? MediaTypeOveride { get; set; }

        public Func<MemoryStream, MediaUploadOptions, Task<MediaUploadResult>> Upload { get; set; }
    }
}
