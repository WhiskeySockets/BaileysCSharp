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

        /// <summary>Baileys <c>handle</c>: the id a newsletter upload returns; it goes on the publish stanza as <c>media_id</c>.</summary>
        [JsonPropertyName("handle")]
        public string? Handle { get; set; }

        /// <summary>Baileys <c>meta_hmac</c> (set for <c>biz-cover-photo</c> uploads).</summary>
        [JsonPropertyName("meta_hmac")]
        public string? MetaHmac { get; set; }

        /// <summary>Baileys <c>fbid</c> (set for <c>biz-cover-photo</c> uploads).</summary>
        [JsonPropertyName("fbid")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? Fbid { get; set; }

        /// <summary>Baileys <c>ts</c> (set for <c>biz-cover-photo</c> uploads).</summary>
        [JsonPropertyName("ts")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? Ts { get; set; }
    }
}
