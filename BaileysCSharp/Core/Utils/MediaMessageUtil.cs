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
    public class MediaMessageUtil
    {
        const string DEF_HOST = "mmg.whatsapp.net";
        const int AES_CHUNK_SIZE = 16;
        const int MAC_LENGTH = 10;

        // one shared client: a new HttpClient per call exhausts sockets (TIME_WAIT) under load
        private static readonly HttpClient SharedHttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60),
        };

        internal static HttpClient HttpClient => SharedHttpClient;

        public static async Task<byte[]> DownloadContentFromMessage(ExternalBlobReference blob, string type, MediaDownloadOptions options)
        {
            var downloadUrl = $"https://{DEF_HOST}{blob.DirectPath}";
            var keys = GetMediaKeys(blob.MediaKey.ToByteArray(), type);
            return await DownloadEncryptedContent(downloadUrl, keys, options, blob.FileEncSha256?.ToByteArray());
        }
        public static async Task<byte[]> DownloadContentFromMessage(Message.Types.HistorySyncNotification blob, string type, MediaDownloadOptions options)
        {
            var downloadUrl = $"https://{DEF_HOST}{blob.DirectPath}";
            var keys = GetMediaKeys(blob.MediaKey.ToByteArray(), type);
            return await DownloadEncryptedContent(downloadUrl, keys, options, blob.FileEncSha256?.ToByteArray());
        }


        private static async Task<byte[]> DownloadEncryptedContent(string downloadUrl, MediaDecryptionKeyInfo keys, MediaDownloadOptions options, byte[]? fileEncSha256 = null)
        {
            var startChunk = 0;
            if (options.StartByte > 0)
            {
                var chunk = ToSmallestChunkSize(options.StartByte);
                if (chunk > 0)
                {
                    startChunk = chunk - AES_CHUNK_SIZE;
                }
            }

            var endChunk = options.EndByte > 0 ? ToSmallestChunkSize(options.EndByte) + AES_CHUNK_SIZE : 0;

            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            request.Headers.TryAddWithoutValidation("Origin", Constants.DEFAULT_ORIGIN);
            if (startChunk > 0)
            {
                var range = $"bytes={startChunk}-";
                if (endChunk > 0)
                {
                    range = $"{range}{endChunk}";
                }
                request.Headers.TryAddWithoutValidation("Range", range);
            }

            using var response = await SharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

            // the MAC and the file hash only cover the complete file: a ranged download cannot be verified
            var isPartial = startChunk > 0 || endChunk > 0;
            return DecryptDownloadedMedia(data, keys, isPartial, startChunk > 0, fileEncSha256);
        }

        /// <summary>
        /// Verifies and decrypts a downloaded media blob. A complete file is <c>ciphertext || mac</c> with
        /// <c>mac = HMAC-SHA256(macKey, iv || ciphertext)[0..10]</c>; a mismatch (or a <paramref name="fileEncSha256"/> mismatch) throws a <see cref="Boom"/> 400.
        /// </summary>
        internal static byte[] DecryptDownloadedMedia(byte[] data, MediaDecryptionKeyInfo keys, bool isPartial = false, bool firstBlockIsIV = false, byte[]? fileEncSha256 = null)
        {
            if (!isPartial)
            {
                if (fileEncSha256 is { Length: > 0 })
                {
                    var actual = System.Security.Cryptography.SHA256.HashData(data);
                    if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(actual, fileEncSha256))
                    {
                        throw new Boom("Media fileEncSha256 mismatch", new BoomData(400));
                    }
                }

                if (data.Length <= MAC_LENGTH)
                {
                    throw new Boom("Media file too short", new BoomData(400));
                }

                var cipherLength = data.Length - MAC_LENGTH;
                var macInput = new byte[keys.IV.Length + cipherLength];
                keys.IV.CopyTo(macInput, 0);
                Buffer.BlockCopy(data, 0, macInput, keys.IV.Length, cipherLength);
                var expectedMac = System.Security.Cryptography.HMACSHA256.HashData(keys.MacKey, macInput).AsSpan(0, MAC_LENGTH);
                if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expectedMac, data.AsSpan(cipherLength, MAC_LENGTH)))
                {
                    throw new Boom("Media MAC mismatch", new BoomData(400));
                }

                data = data.Slice(0, cipherLength);
            }

            var decryptLength = ToSmallestChunkSize(data.Length);
            data = data.Slice(0, decryptLength);

            var iv = keys.IV;
            if (firstBlockIsIV)
            {
                iv = data.Slice(0, AES_CHUNK_SIZE);
                data = data.Slice(AES_CHUNK_SIZE);
            }

            return CryptoUtils.DecryptAesCbcWithIV(data, keys.CipherKey, iv);
        }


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
            { "Sticker","/mms/sticker" },
            { "thumbnail-link","/mms/sticker" },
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

        public static async Task<MediaUploadResult> GetWAUploadToServer(SocketConfig socketConfig, MemoryStream stream, MediaUploadOptions options, Func<bool, Task<MediaConnInfo>> refreshMediaConn)
        {

            List<MediaUploadResult> urls = new List<MediaUploadResult>();
            var uploadInfo = await refreshMediaConn(false);
            var body = stream.ToArray();

            options.FileEncSha256B64 = EncodeBase64EncodedStringForUpload(options.FileEncSha256B64);
            uploadInfo.Hosts.Reverse();
            foreach (var item in uploadInfo.Hosts)
            {
                socketConfig.Logger.Debug($"uploading to {item.HostName}");
                var auth = EncodeURIComponent(uploadInfo.Auth);
                var url = $"https://{item.HostName}{MEDIA_PATH_MAP[options.MediaType]}/{options.FileEncSha256B64}?auth={auth}&token={options.FileEncSha256B64}";

                try
                {
                    if (item.MaxContentLengthBytes > 0 && body.Length > item.MaxContentLengthBytes)
                    {
                        throw new Boom($"Body too large for {item.HostName}");
                    }
                    using (var httpClient = new HttpClient())
                    {
                        // Set headers
                        httpClient.DefaultRequestHeaders.Add("Origin", Constants.DEFAULT_ORIGIN);

                        // Create ByteArrayContent with the data and set the media type
                        ByteArrayContent content = new ByteArrayContent(body);
                        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");

                        HttpResponseMessage response = await httpClient.PostAsync(url, content);


                        // Check the response status
                        if (response.IsSuccessStatusCode)
                        {
                            var json = await response.Content.ReadAsStringAsync();
                            var result = JsonSerializer.Deserialize<MediaUploadResult>(json);
                            if (result != null)
                            {
                                urls.Add(result);
                                break;
                            }
                        }
                        else
                        {
                            Console.WriteLine($"Error: {response.StatusCode}");
                        }


                    }
                }
                catch (Exception ex)
                {

                }
            }

            return urls.FirstOrDefault();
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
