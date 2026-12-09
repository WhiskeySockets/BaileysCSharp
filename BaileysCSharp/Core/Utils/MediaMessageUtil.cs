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
            { "md-msg-hist","/mms/md-app-state" }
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



        /// <summary>Baileys <c>getUrlFromDirectPath</c>.</summary>
        public static string GetUrlFromDirectPath(string directPath, string host = DEF_HOST) => $"https://{host}{directPath}";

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
