using Proto;
using BaileysCSharp.Core.Types.Sending.Interfaces;

namespace BaileysCSharp.Core.Types.Sending.NonMedia
{

    public class MessageGenerationOptionsFromContent : IMiscMessageGenerationOptions
    {
        public WebMessageInfo Quoted { get; set; }
        public ulong Timestamp { get; set; }
        public ulong? EphemeralExpiration { get; set; }
        public List<string>? StatusJidList { get; set; }
        public bool GroupStatus { get; set; }
        public List<string>? StatusMentions { get; set; }
        public string MessageID { get; set; }
        public ulong? MediaUploadTimeoutMs { get; set; }
        public string? BackgroundColor { get; set; }
        public ulong? Font { get; set; }
    }
}
