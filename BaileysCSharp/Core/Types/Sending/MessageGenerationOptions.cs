using Proto;
using System.IO;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending.Interfaces;
using BaileysCSharp.Core.Utils.Extensions;


namespace BaileysCSharp.Core.Types.Sending
{
    public class MessageGenerationOptions : IMessageGenerationOptions
    {
        public MessageGenerationOptions(IMiscMessageGenerationOptions? options)
        {
            this.CopyMatchingValues(options);
        }

        public string UserJid { get; set; }
        public ulong Timestamp { get; set; }
        public WebMessageInfo Quoted { get; set; }
        public ulong? EphemeralExpiration { get; set; }
        public string MessageID { get; set; }
        public ILogger Logger { get; set; }
        public string? MediaTypeOveride { get; set; }
        public Func<Stream, MediaUploadOptions, Task<MediaUploadResult>> Upload { get; set; }

        /// <summary>Baileys <c>getUrlInfo</c>: builds the link preview of an URL found in a text message. Null means no automatic previews.</summary>
        public Func<string, Task<WAUrlInfo?>>? GetUrlInfo { get; set; }
        public ulong? MediaUploadTimeoutMs { get; set; }
        public string? BackgroundColor { get; set; }
        public ulong? Font { get; set; }
        public List<string>? StatusJidList { get; set; }
        public bool GroupStatus { get; set; }
        public List<string>? StatusMentions { get; set; }
    }
}
