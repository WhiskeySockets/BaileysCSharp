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

    public class MediaUploadResult
    {
        [JsonPropertyName("url")]
        public string Url { get; set; }

        [JsonPropertyName("direct_path")]
        public string DirectPath { get; set; }
    }
}
