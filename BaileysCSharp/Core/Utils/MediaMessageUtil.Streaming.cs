using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using Proto;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Streaming media transfer (Baileys <c>messages-media.ts</c>: <c>encryptedStream</c>, <c>downloadEncryptedContent</c>,
    /// <c>getWAUploadToServer</c>). Nothing here holds a whole file in memory except the byte[] download wrapper.
    /// </summary>
    public static partial class MediaMessageUtil
    {
        private const int StreamBufferSize = 64 * 1024;

        /// <summary>Baileys <c>DEFAULT_UPLOAD_IDLE_TIMEOUT_MS</c>: an upload with no network activity for this long is abandoned and the next host is tried.</summary>
        public const int DefaultUploadIdleTimeoutMs = 60_000;

        // one shared client: a new HttpClient per call exhausts sockets (TIME_WAIT) under load. It does not follow redirects itself:
        // SendMediaRequestAsync checks every redirect target
        private static readonly HttpClient SharedHttpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };

        // plain GETs of caller-chosen urls (product images): redirects are followed
        private static readonly HttpClient GeneralHttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60),
        };

        // uploads of large files must not be cut by a blanket timeout; an idle timeout (MediaUploadOptions.TimeOutMs) applies instead
        private static readonly HttpClient UploadHttpClient = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        internal static HttpClient HttpClient => GeneralHttpClient;

        // ------------------------------------------------------------------------------------------------ download

        public static async Task<byte[]> DownloadContentFromMessage(ExternalBlobReference blob, string type, MediaDownloadOptions options, HttpClient? client = null)
        {
            using var output = new MemoryStream();
            await DownloadEncryptedContentAsync(GetUrlFromDirectPath(blob.DirectPath, options.Host ?? DEF_HOST), GetMediaKeys(blob.MediaKey.ToByteArray(), type), options, output,
                blob.FileEncSha256?.ToByteArray(), stageOutput: false, client: client).ConfigureAwait(false);
            return output.ToArray();
        }

        public static async Task<byte[]> DownloadContentFromMessage(Message.Types.HistorySyncNotification blob, string type, MediaDownloadOptions options, HttpClient? client = null)
        {
            using var output = new MemoryStream();
            await DownloadEncryptedContentAsync(GetUrlFromDirectPath(blob.DirectPath, options.Host ?? DEF_HOST), GetMediaKeys(blob.MediaKey.ToByteArray(), type), options, output,
                blob.FileEncSha256?.ToByteArray(), stageOutput: false, client: client).ConfigureAwait(false);
            return output.ToArray();
        }

        /// <summary>
        /// Downloads, verifies and decrypts media into <paramref name="output"/> without holding it in memory: the plaintext is staged in a temp file and
        /// copied to <paramref name="output"/> only after the MAC (and file hash) check passed. Ranged downloads (<see cref="MediaDownloadOptions"/>
        /// start/end) cannot be verified and are written directly.
        /// </summary>
        public static Task DownloadContentFromMessage(ExternalBlobReference blob, string type, MediaDownloadOptions options, Stream output, CancellationToken ct = default)
            => DownloadEncryptedContentAsync(GetUrlFromDirectPath(blob.DirectPath, options.Host ?? DEF_HOST), GetMediaKeys(blob.MediaKey.ToByteArray(), type), options, output,
                blob.FileEncSha256?.ToByteArray(), stageOutput: true, ct: ct);

        /// <summary>Baileys <c>MAX_MEDIA_REDIRECTS</c>.</summary>
        internal const int MaxMediaRedirects = 5;

        /// <summary>
        /// Baileys <c>downloadEncryptedContent</c> redirect rule: a redirect must stay on the host of the download or go to a WhatsApp media
        /// host (https, default port, no credentials), so it cannot take the download somewhere the URL check refused.
        /// </summary>
        internal static bool IsAllowedMediaRedirect(Uri next, string initialAuthority)
            => next.Scheme == Uri.UriSchemeHttps
               && string.IsNullOrEmpty(next.UserInfo)
               && (string.Equals(next.Authority, initialAuthority, StringComparison.OrdinalIgnoreCase)
                   || (next.IsDefaultPort && IsWhatsAppMediaHost(next.Host)));

        /// <summary>
        /// GET of a media URL with manual redirects (Baileys <c>getHttpStream</c> with <c>isAllowedRedirect</c>): at most <see cref="MaxMediaRedirects"/>,
        /// each to an allowed target, otherwise a <see cref="Boom"/> 400. The client must not follow redirects itself.
        /// </summary>
        internal static async Task<HttpResponseMessage> SendMediaRequestAsync(HttpClient client, string url, string? range, CancellationToken ct)
        {
            var current = new Uri(url);
            var initialAuthority = current.Authority;
            for (var redirects = 0; ; redirects++)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("Origin", Constants.DEFAULT_ORIGIN);
                if (range != null)
                {
                    request.Headers.TryAddWithoutValidation("Range", range);
                }

                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var location = response.Headers.Location;
                // only the redirect statuses; a 304 with a Location is not a redirect
                if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                        or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) || location == null)
                {
                    return response;
                }

                response.Dispose();
                var next = new Uri(current, location);
                if (redirects >= MaxMediaRedirects || !IsAllowedMediaRedirect(next, initialAuthority))
                {
                    throw new Boom("Media redirect is not allowed", new BoomData(400, new Dictionary<string, string> { ["url"] = next.Authority }));
                }

                current = next;
            }
        }

        /// <summary>Baileys <c>downloadEncryptedContent</c>, including the <c>Range</c> request for start/end byte downloads.</summary>
        internal static async Task DownloadEncryptedContentAsync(string downloadUrl, MediaDecryptionKeyInfo keys, MediaDownloadOptions options, Stream output,
            byte[]? fileEncSha256 = null, bool stageOutput = true, HttpClient? client = null, CancellationToken ct = default)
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

            string? range = null;
            if (startChunk > 0 || endChunk > 0)
            {
                range = $"bytes={startChunk}-";
                if (endChunk > 0)
                {
                    range = $"{range}{endChunk}";
                }
            }

            using var response = await SendMediaRequestAsync(client ?? SharedHttpClient, downloadUrl, range, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode(); // an HttpRequestException carries the status (404 / 410 mean the media must be re-uploaded)
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            // the MAC and the file hash only cover the complete file: a ranged download cannot be verified
            var isPartial = startChunk > 0 || endChunk > 0;
            if (isPartial)
            {
                await DecryptRangeAsync(body, output, keys, options, startChunk > 0, ct).ConfigureAwait(false);
            }
            else if (!stageOutput)
            {
                await DecryptVerifiedAsync(body, output, keys, fileEncSha256, ct).ConfigureAwait(false);
            }
            else
            {
                await using var staging = CreateTempStream();
                await DecryptVerifiedAsync(body, staging, keys, fileEncSha256, ct).ConfigureAwait(false);
                staging.Position = 0;
                await staging.CopyToAsync(output, StreamBufferSize, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Verifies and decrypts a downloaded media blob. A complete file is <c>ciphertext || mac</c> with
        /// <c>mac = HMAC-SHA256(macKey, iv || ciphertext)[0..10]</c>; a mismatch (or a <paramref name="fileEncSha256"/> mismatch) throws a <see cref="Boom"/> 400.
        /// </summary>
        internal static byte[] DecryptDownloadedMedia(byte[] data, MediaDecryptionKeyInfo keys, bool isPartial = false, bool firstBlockIsIV = false, byte[]? fileEncSha256 = null)
        {
            using var input = new MemoryStream(data);
            using var output = new MemoryStream();
            if (isPartial)
            {
                DecryptRangeAsync(input, output, keys, new MediaDownloadOptions(), firstBlockIsIV, default).GetAwaiter().GetResult();
            }
            else
            {
                DecryptVerifiedAsync(input, output, keys, fileEncSha256, default).GetAwaiter().GetResult();
            }
            return output.ToArray();
        }

        /// <summary>
        /// Streaming decrypt of a complete file (<c>ciphertext || mac</c>). The plaintext is written to <paramref name="output"/> as it is decrypted; the
        /// file hash and MAC are checked once the end is reached and a mismatch throws, so on failure <paramref name="output"/> holds unverified data
        /// and must be discarded.
        /// </summary>
        internal static async Task DecryptVerifiedAsync(Stream input, Stream output, MediaDecryptionKeyInfo keys, byte[]? fileEncSha256, CancellationToken ct)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var decryptor = aes.CreateDecryptor(keys.CipherKey, keys.IV);
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, keys.MacKey);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hmac.AppendData(keys.IV);

            var buf = new byte[StreamBufferSize + MAC_LENGTH + 2 * AES_CHUNK_SIZE];
            var outBuf = new byte[buf.Length + AES_CHUNK_SIZE];
            var have = 0;
            long total = 0;

            while (true)
            {
                var n = await input.ReadAsync(buf.AsMemory(have, StreamBufferSize), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                sha.AppendData(buf, have, n);
                total += n;
                have += n;

                // the last MAC_LENGTH bytes may be the MAC: never decrypt into them
                var usable = have - MAC_LENGTH;
                var take = usable > 0 ? ToSmallestChunkSize(usable) : 0;
                if (take > 0)
                {
                    hmac.AppendData(buf, 0, take);
                    var written = decryptor.TransformBlock(buf, 0, take, outBuf, 0);
                    await output.WriteAsync(outBuf.AsMemory(0, written), ct).ConfigureAwait(false);
                    Buffer.BlockCopy(buf, take, buf, 0, have - take);
                    have -= take;
                }
            }

            var actualSha = sha.GetHashAndReset();
            if (fileEncSha256 is { Length: > 0 } && !CryptographicOperations.FixedTimeEquals(actualSha, fileEncSha256))
            {
                throw new Boom("Media fileEncSha256 mismatch", new BoomData(400));
            }

            if (total <= MAC_LENGTH)
            {
                throw new Boom("Media file too short", new BoomData(400));
            }

            var cipherRemainder = have - MAC_LENGTH;
            hmac.AppendData(buf, 0, cipherRemainder);
            var expectedMac = hmac.GetHashAndReset().AsSpan(0, MAC_LENGTH).ToArray();
            if (!CryptographicOperations.FixedTimeEquals(expectedMac, buf.AsSpan(cipherRemainder, MAC_LENGTH)))
            {
                throw new Boom("Media MAC mismatch", new BoomData(400));
            }

            // bytes after the last whole AES block are dropped, as before
            byte[] tail;
            try
            {
                tail = decryptor.TransformFinalBlock(buf, 0, ToSmallestChunkSize(cipherRemainder));
            }
            catch (CryptographicException ex)
            {
                throw new Boom("Media decryption failed: " + ex.Message, new BoomData(400));
            }
            await output.WriteAsync(tail, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Streaming decrypt of a ranged download (Baileys <c>downloadEncryptedContent</c> transform): the block before the range is the IV, bytes outside
        /// [startByte, endByte] are trimmed, and padding is not checked when an end byte cuts the file. Cannot be verified.
        /// </summary>
        private static async Task DecryptRangeAsync(Stream input, Stream output, MediaDecryptionKeyInfo keys, MediaDownloadOptions options, bool firstBlockIsIV, CancellationToken ct)
        {
            long startByte = options.StartByte;
            long endByte = options.EndByte;
            long bytesFetched = firstBlockIsIV ? ToSmallestChunkSize(options.StartByte) : 0;

            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            // an end byte that is not EOF: stop PKCS7 handling, it would throw
            aes.Padding = endByte > 0 ? PaddingMode.None : PaddingMode.PKCS7;
            ICryptoTransform? decryptor = null;

            var remaining = Array.Empty<byte>();
            var chunk = new byte[StreamBufferSize];

            async Task Push(byte[] bytes, int length)
            {
                var start = 0;
                var end = length;
                if (startByte > 0 && bytesFetched < startByte)
                {
                    start = (int)Math.Min(Math.Max(startByte - bytesFetched, 0), length);
                }
                if (endByte > 0 && bytesFetched + length >= endByte)
                {
                    end = (int)Math.Min(Math.Max(endByte - bytesFetched, 0), length);
                }
                if (end > start)
                {
                    await output.WriteAsync(bytes.AsMemory(start, end - start), ct).ConfigureAwait(false);
                }
                bytesFetched += length;
            }

            try
            {
                while (true)
                {
                    var n = await input.ReadAsync(chunk, ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }

                    var data = new byte[remaining.Length + n];
                    Buffer.BlockCopy(remaining, 0, data, 0, remaining.Length);
                    Buffer.BlockCopy(chunk, 0, data, remaining.Length, n);

                    var decryptLength = ToSmallestChunkSize(data.Length);
                    remaining = data.AsSpan(decryptLength).ToArray();
                    var offset = 0;
                    var count = decryptLength;

                    if (decryptor == null)
                    {
                        var iv = keys.IV;
                        if (firstBlockIsIV)
                        {
                            if (count < AES_CHUNK_SIZE)
                            {
                                // not enough data for the IV block yet
                                remaining = data;
                                continue;
                            }
                            iv = data.AsSpan(0, AES_CHUNK_SIZE).ToArray();
                            offset = AES_CHUNK_SIZE;
                            count -= AES_CHUNK_SIZE;
                        }
                        decryptor = aes.CreateDecryptor(keys.CipherKey, iv);
                    }

                    if (count > 0)
                    {
                        var plain = new byte[count + AES_CHUNK_SIZE];
                        var written = decryptor.TransformBlock(data, offset, count, plain, 0);
                        await Push(plain, written).ConfigureAwait(false);
                    }
                }

                if (decryptor != null)
                {
                    var tail = decryptor.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    await Push(tail, tail.Length).ConfigureAwait(false);
                }
            }
            finally
            {
                decryptor?.Dispose();
            }
        }

        // ------------------------------------------------------------------------------------------------ encrypt

        /// <summary>
        /// Baileys <c>encryptedStream</c>: AES-256-CBC encrypts <paramref name="media"/> into a temp file chunk by chunk while computing the plain sha256,
        /// the encrypted sha256 and the MAC (<c>HMAC-SHA256(macKey, iv || ciphertext)[0..10]</c>, appended to the file). The returned
        /// <see cref="MediaEncryptResult.EncWriteStream"/> is positioned at 0 and deletes its file when disposed; the caller disposes it after the upload.
        /// </summary>
        internal static async Task<MediaEncryptResult> EncryptedStreamAsync(Stream media, string mediaType, byte[]? mediaKey = null, CancellationToken ct = default)
        {
            mediaKey ??= RandomNumberGenerator.GetBytes(32);
            var keys = GetMediaKeys(mediaKey, mediaType);

            if (media.CanSeek)
            {
                media.Position = 0;
            }

            var encFile = CreateTempStream();
            try
            {
                using var aes = Aes.Create();
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using var encryptor = aes.CreateEncryptor(keys.CipherKey, keys.IV);
                using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, keys.MacKey);
                using var shaPlain = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var shaEnc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hmac.AppendData(keys.IV);

                async Task OnChunk(byte[] data, int length)
                {
                    if (length == 0) return;
                    shaEnc.AppendData(data, 0, length);
                    hmac.AppendData(data, 0, length);
                    await encFile.WriteAsync(data.AsMemory(0, length), ct).ConfigureAwait(false);
                }

                var buf = new byte[StreamBufferSize + AES_CHUNK_SIZE];
                var outBuf = new byte[buf.Length + AES_CHUNK_SIZE];
                var have = 0;
                ulong fileLength = 0;

                while (true)
                {
                    var n = await media.ReadAsync(buf.AsMemory(have, StreamBufferSize), ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }
                    shaPlain.AppendData(buf, have, n);
                    fileLength += (ulong)n;
                    have += n;

                    // the transform takes whole blocks only; the remainder waits for the next read
                    var take = ToSmallestChunkSize(have);
                    if (take > 0)
                    {
                        var written = encryptor.TransformBlock(buf, 0, take, outBuf, 0);
                        await OnChunk(outBuf, written).ConfigureAwait(false);
                        Buffer.BlockCopy(buf, take, buf, 0, have - take);
                        have -= take;
                    }
                }

                var final = encryptor.TransformFinalBlock(buf, 0, have);
                await OnChunk(final, final.Length).ConfigureAwait(false);

                var mac = hmac.GetHashAndReset().AsSpan(0, MAC_LENGTH).ToArray();
                shaEnc.AppendData(mac);
                await encFile.WriteAsync(mac, ct).ConfigureAwait(false);
                await encFile.FlushAsync(ct).ConfigureAwait(false);
                encFile.Position = 0;

                return new MediaEncryptResult()
                {
                    EncWriteStream = encFile,
                    FileEncSha256 = shaEnc.GetHashAndReset(),
                    FileLength = fileLength,
                    FileSha256 = shaPlain.GetHashAndReset(),
                    Mac = mac,
                    MediaKey = mediaKey,
                };
            }
            catch
            {
                await encFile.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>A read/write temp file that is deleted when the stream is disposed.</summary>
        internal static FileStream CreateTempStream()
        {
            var path = Path.Combine(Path.GetTempPath(), $"baileys-{Guid.NewGuid():N}.tmp");
            return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, StreamBufferSize,
                FileOptions.DeleteOnClose | FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        // ------------------------------------------------------------------------------------------------ upload

        // Same mapping as WA Web (WAWebMmsMediaTypes): channel documents keep /mms/document.
        private static readonly Dictionary<string, string> NewsletterMediaPaths = new(StringComparer.OrdinalIgnoreCase)
        {
            ["audio"] = "/newsletter/newsletter-audio",
            ["gif"] = "/newsletter/newsletter-gif",
            ["image"] = "/newsletter/newsletter-image",
            ["ptt"] = "/newsletter/newsletter-ptt",
            ["ptv"] = "/newsletter/newsletter-ptv",
            ["sticker"] = "/newsletter/newsletter-sticker",
            ["video"] = "/newsletter/newsletter-video",
        };

        /// <summary>
        /// The upload path of a media type: for a newsletter upload the <c>/newsletter/newsletter-*</c> path of the type when it has one (Baileys
        /// <c>NEWSLETTER_MEDIA_PATHS</c>), else the regular <see cref="MEDIA_PATH_MAP"/> path. The type is matched ignoring case.
        /// </summary>
        internal static string ResolveUploadPath(string mediaType, bool newsletter)
        {
            if (newsletter && NewsletterMediaPaths.TryGetValue(mediaType, out var path))
            {
                return path;
            }

            if (MEDIA_PATH_MAP.TryGetValue(mediaType, out path))
            {
                return path;
            }

            var match = MEDIA_PATH_MAP.FirstOrDefault(x => string.Equals(x.Key, mediaType, StringComparison.OrdinalIgnoreCase));
            return match.Key != null ? match.Value : MEDIA_PATH_MAP[mediaType];
        }

        public static Task<MediaUploadResult> GetWAUploadToServer(SocketConfig socketConfig, Stream stream, MediaUploadOptions options, Func<bool, Task<MediaConnInfo>> refreshMediaConn)
            => GetWAUploadToServer(socketConfig, stream, options, refreshMediaConn, null);

        /// <summary>
        /// Baileys <c>getWAUploadToServer</c>: POSTs the (already encrypted) stream to every media host in order, custom hosts first, and returns the first
        /// success. A failed host refreshes the media connection (new auth) and the next host is tried; after all hosts failed a <see cref="Boom"/> 500 is
        /// thrown. The stream is streamed, never buffered, and rewound for every attempt.
        /// </summary>
        internal static async Task<MediaUploadResult> GetWAUploadToServer(SocketConfig socketConfig, Stream stream, MediaUploadOptions options,
            Func<bool, Task<MediaConnInfo>> refreshMediaConn, HttpClient? client)
        {
            var uploadInfo = await refreshMediaConn(false).ConfigureAwait(false);
            var hosts = (socketConfig.CustomUploadHosts ?? [])
                .Select(h => new MediaHost { HostName = h })
                .Concat(uploadInfo.Hosts ?? [])
                .ToList();

            var fileEncSha256B64 = EncodeBase64EncodedStringForUpload(options.FileEncSha256B64);
            var http = client ?? UploadHttpClient;

            foreach (var host in hosts)
            {
                socketConfig.Logger.Debug($"uploading to {host.HostName}");
                var auth = EncodeURIComponent(uploadInfo.Auth ?? "");
                // WA Web only asks the server to generate thumbnails for channel images and videos (WAWebMediaGatingUtils), not for gifs or PTVs (#3069)
                var serverThumb = options.Newsletter && options.MediaType is "image" or "video" ? "&server_thumb_gen=1" : "";
                var url = $"https://{host.HostName}{ResolveUploadPath(options.MediaType, options.Newsletter)}/{fileEncSha256B64}?auth={auth}&token={fileEncSha256B64}{serverThumb}";

                try
                {
                    if (host.MaxContentLengthBytes > 0 && stream.CanSeek && stream.Length > host.MaxContentLengthBytes)
                    {
                        throw new Boom($"Body too large for {host.HostName}");
                    }

                    // an idle timeout: it restarts whenever bytes move, so it ends an upload to a host that went silent but not a large
                    // upload that is still going (Baileys DEFAULT_UPLOAD_IDLE_TIMEOUT_MS). Without it a stalled host kept the send pending
                    // forever and the next host was never tried.
                    var idleTimeout = TimeSpan.FromMilliseconds(options.TimeOutMs is > 0 ? options.TimeOutMs.Value : DefaultUploadIdleTimeoutMs);
                    using var cts = new CancellationTokenSource(idleTimeout);
                    using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new RewindingStreamContent(stream, () => cts.CancelAfter(idleTimeout)) };
                    request.Headers.TryAddWithoutValidation("Origin", Constants.DEFAULT_ORIGIN);
                    request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");

                    using var response = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
                    cts.CancelAfter(idleTimeout);
                    var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

                    MediaUploadResult? result = null;
                    if (response.IsSuccessStatusCode)
                    {
                        result = JsonSerializer.Deserialize<MediaUploadResult>(json);
                    }

                    if (!string.IsNullOrEmpty(result?.Url) || !string.IsNullOrEmpty(result?.DirectPath))
                    {
                        return result!;
                    }

                    // the auth may have expired
                    try { uploadInfo = await refreshMediaConn(true).ConfigureAwait(false); }
                    catch (Exception refreshError) when (refreshError is not OperationCanceledException)
                    {
                        socketConfig.Logger.Warn($"media connection refresh failed: {refreshError.Message}");
                    }
                    throw new Boom($"upload failed, status {(int)response.StatusCode}: {json}");
                }
                catch (Exception ex)
                {
                    socketConfig.Logger.Warn($"Error in uploading to {host.HostName}: {ex.Message}");
                }
            }

            throw new Boom("Media upload failed on all hosts", new BoomData(500));
        }

        /// <summary>
        /// Request body that streams a seekable stream from its start on every send and leaves the stream open. The copy honours the request's
        /// cancellation (an abandoned upload stops reading the file) and reports every written chunk through <c>onProgress</c> (the idle timeout).
        /// </summary>
        private sealed class RewindingStreamContent : HttpContent
        {
            private readonly Stream stream;
            private readonly Action? onProgress;

            public RewindingStreamContent(Stream stream, Action? onProgress = null)
            {
                this.stream = stream;
                this.onProgress = onProgress;
            }

            protected override Task SerializeToStreamAsync(Stream target, TransportContext? context)
                => SerializeToStreamAsync(target, context, CancellationToken.None);

            protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancellationToken)
            {
                if (stream.CanSeek) stream.Position = 0;
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(StreamBufferSize);
                try
                {
                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        try { onProgress?.Invoke(); }
                        catch (ObjectDisposedException) { /* the attempt is over */ }
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                if (stream.CanSeek)
                {
                    length = stream.Length;
                    return true;
                }
                length = 0;
                return false;
            }
        }
    }
}
