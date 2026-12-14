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

        /// <summary>The server-generated thumbnail of a channel image or video (<c>thumbnail_info</c> of the upload response).</summary>
        [JsonPropertyName("thumbnail_info")]
        public MediaUploadThumbnailInfo? ThumbnailInfo { get; set; }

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

    public class MediaUploadThumbnailInfo
    {
        [JsonPropertyName("thumbnail_direct_path")]
        public string? ThumbnailDirectPath { get; set; }

        /// <summary>Base64 SHA-256 of the server-generated thumbnail.</summary>
        [JsonPropertyName("thumbnail_sha256")]
        public string? ThumbnailSha256 { get; set; }
    }
}
