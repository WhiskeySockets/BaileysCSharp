using Proto;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.JidUtils;
using static BaileysCSharp.Core.Utils.MediaMessageUtil;
using static Proto.Message.Types;

namespace BaileysCSharp.Core.Types.Media
{

    public class MediaUploadOptions
    {
        public string FileEncSha256B64 { get; set; }
        public string MediaType { get; set; }
        public ulong? TimeOutMs { get; set; }

        /// <summary>Baileys <c>newsletter</c> upload option: the (unencrypted) media of a channel goes to the <c>/newsletter/newsletter-*</c> paths.</summary>
        public bool Newsletter { get; set; }
    }
}
