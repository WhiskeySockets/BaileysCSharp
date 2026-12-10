using Org.BouncyCastle.Asn1.X509;
using Proto;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using static Proto.Message.Types.BCallMessage.Types;
using static Proto.Message.Types.InteractiveMessage.Types;
using static System.Runtime.InteropServices.JavaScript.JSType;
using System.Text.Json;

namespace BaileysCSharp.Core.Utils
{
    public static partial class MediaMessageUtil
    {
        const string DEF_HOST = "mmg.whatsapp.net";

        /// <summary>Baileys <c>DEF_MEDIA_HOST</c>: the media CDN host used until a media_conn supplied one.</summary>
        public const string DefaultMediaHost = DEF_HOST;
        const int AES_CHUNK_SIZE = 16;
        const int MAC_LENGTH = 10;



        public static MediaDecryptionKeyInfo GetMediaKeys(byte[] buffer, string mediaType)
        {
            var expandedMediaKey = CryptoUtils.HKDF(buffer, 112, [], HkdfInfoKey(mediaType));
            return new MediaDecryptionKeyInfo()
            {
                IV = expandedMediaKey.Slice(0, 16),
                CipherKey = expandedMediaKey.Slice(16, 48),
                MacKey = expandedMediaKey.Slice(48, 80)
            };
        }

        public static byte[] HkdfInfoKey(string type)
        {
            type = type.ToLower();
            // WAWebCryptoMediaTypeInfo: the group history bundle's info is the bare "Group History", not "WhatsApp ... Keys"
            if (type == "group-history")
            {
                return Encoding.UTF8.GetBytes(Constants.MEDIA_HKDF_KEY_MAPPING[type]);
            }

            var hkdfInfo = Constants.MEDIA_HKDF_KEY_MAPPING[type];
            return Encoding.UTF8.GetBytes($"WhatsApp {hkdfInfo} Keys");
        }


        public static int ToSmallestChunkSize(int number)
        {
            return (number / AES_CHUNK_SIZE) * AES_CHUNK_SIZE;
        }


        public static Dictionary<string, string> MEDIA_PATH_MAP = new Dictionary<string, string>()
        {
            { "Image","/mms/image" },
            { "Video","/mms/video" },
            { "Document","/mms/document" },
            { "Audio","/mms/audio" },
            { "Sticker","/mms/image" },
            { "thumbnail-link","/mms/image" },
            { "product-catalog-image","/product/image" },
            { "biz-cover-photo","/pps/biz-cover-photo" },
            { "md-app-state","" },
            { "md-msg-hist","/mms/md-app-state" },
            { "group-history","/mms/group-history" }
        };

        public static int GetStatusCodeForMediaRetry(string errorCode)
        {
            switch (errorCode)
            {
                case "1":
                    return 200;
                case "2":
                    return 404;
                case "3":
                    return 412;
                case "0":
                    return 418;
                default:
                    return 418;
            }
        }



        /// <summary>
        /// Baileys <c>getUrlFromDirectPath</c>. <paramref name="directPath"/> comes from the message, so it must be a plain path: anything that could change
        /// the host the request goes to (<c>@attacker.example/x</c>, <c>.attacker.example/x</c>, <c>//attacker.example/x</c>) is a <see cref="Boom"/> 400.
        /// <paramref name="host"/> is trusted (our own media connection).
        /// </summary>
        public static string GetUrlFromDirectPath(string directPath, string host = DEF_HOST)
        {
            if (string.IsNullOrEmpty(directPath) || !directPath.StartsWith('/') || directPath.StartsWith("//"))
            {
                throw InvalidMediaUrl("Invalid media directPath");
            }

            var url = $"https://{host}{directPath}";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || !Uri.TryCreate($"https://{host}", UriKind.Absolute, out var expected))
            {
                throw InvalidMediaUrl("Invalid media URL");
            }

            if (parsed.Scheme != Uri.UriSchemeHttps || !string.Equals(parsed.Authority, expected.Authority, StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidMediaUrl("Invalid media URL");
            }

            return url;
        }

        private static Boom InvalidMediaUrl(string message) => new(message, new BoomData(400));

        // Some media messages (stickers, voice notes, images) carry a url on a.whatsapp.net, which does not resolve; their directPath is valid
        private const string PlaceholderMediaHost = "a.whatsapp.net";
        private const string MediaHostDomain = "whatsapp.net";

        /// <summary>Baileys <c>isWhatsAppMediaHost</c>: whether a host may serve WhatsApp media. Only WhatsApp's own domain is accepted (not the placeholder host).</summary>
        public static bool IsWhatsAppMediaHost(string? host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            var hostname = host.ToLowerInvariant();
            return hostname != PlaceholderMediaHost && hostname.EndsWith("." + MediaHostDomain, StringComparison.Ordinal);
        }


        /// <summary>Baileys <c>REUPLOAD_REQUIRED_STATUS</c>: a download failing with 404 or 410 means the media expired and must be re-uploaded by the phone.</summary>
        public static bool IsReuploadRequired(Exception? error)
        {
            int? status = error switch
            {
                HttpRequestException { StatusCode: { } code } => (int)code,
                Boom { Data: { } data } => data.StatusCode,
                _ => null,
            };
            return status is 404 or 410;
        }

        public static string EncodeBase64EncodedStringForUpload(string b64)
        {
            string encoded = EncodeURIComponent(
                b64
                .Replace('+', '-')
                .Replace('/', '_')
                .Replace("=", "")
            );
            return encoded;
        }

        public static string EncodeURIComponent(string str)
        {
            string encoded = Uri.EscapeDataString(str);
            return encoded;
        }
    }
}
