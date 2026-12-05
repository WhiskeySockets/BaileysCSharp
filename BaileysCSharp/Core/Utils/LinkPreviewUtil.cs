using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending;
using Proto;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Open Graph data of a page.</summary>
    public sealed record OpenGraphInfo(string? Title, string? Description, string? Url, string? ImageUrl);

    /// <summary>
    /// Link previews: Baileys <c>Utils/link-preview.ts</c> (<c>getUrlInfo</c>) and <c>generateLinkPreviewIfRequired</c> (messages.ts). The page is fetched with a
    /// short timeout and a size cap, its Open Graph / Twitter / title tags are read with a small regex parser (no HTML library), and the image becomes a
    /// JPEG thumbnail (and, optionally, an uploaded <c>thumbnail-link</c> media).
    /// </summary>
    public static class LinkPreviewUtil
    {
        /// <summary>Baileys <c>URL_REGEX</c>.</summary>
        private static readonly Regex UrlRegex = new(@"https://(?![^:@/\s]+:[^:@/\s]+@)[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}(:\d+)?(/[^\s]*)?", RegexOptions.Compiled);

        private static readonly Regex MetaTagRegex = new(@"<meta\b([^>]*)>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex LinkTagRegex = new(@"<link\b([^>]*)>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex AttributeRegex = new(@"([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))", RegexOptions.Compiled);
        private static readonly Regex TitleRegex = new(@"<title\b[^>]*>(.*?)</title>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex CommentRegex = new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);
        private static readonly Regex ScriptStyleRegex = new(@"<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex HeadEndRegex = new(@"</head\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // one shared client; redirects are followed by hand (same host only, like Baileys) and each fetch has its own timeout
        private static readonly HttpClient SharedClient = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
        })
        { Timeout = Timeout.InfiniteTimeSpan };

        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

        /// <summary>Baileys <c>extractUrlFromText</c>: the first https URL in the text.</summary>
        public static string? ExtractUrlFromText(string? text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var match = UrlRegex.Match(text);
            return match.Success ? match.Value : null;
        }

        /// <summary>
        /// Baileys <c>generateLinkPreviewIfRequired</c>: the preview of the first URL of <paramref name="text"/>, or null when there is none, no
        /// <paramref name="getUrlInfo"/>, or it failed (the failure is logged, never thrown).
        /// </summary>
        public static async Task<WAUrlInfo?> GenerateLinkPreviewIfRequired(string? text, Func<string, Task<WAUrlInfo?>>? getUrlInfo, ILogger? logger)
        {
            var url = ExtractUrlFromText(text);
            if (getUrlInfo == null || url == null)
            {
                return null;
            }

            try
            {
                return await getUrlInfo(url).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.Warn($"url generation failed: {ex.Message}");
                return null;
            }
        }

        // ------------------------------------------------------------------------------------------ parsing

        /// <summary>Reads the Open Graph, Twitter card, canonical link and title tags of an HTML page.</summary>
        public static OpenGraphInfo ParseOpenGraph(string html, Uri? baseUri = null)
        {
            if (string.IsNullOrEmpty(html))
            {
                return new OpenGraphInfo(null, null, null, null);
            }

            // only the head carries the tags; scripts and comments may contain look-alike markup
            html = CommentRegex.Replace(html, "");
            var headEnd = HeadEndRegex.Match(html);
            if (headEnd.Success)
            {
                html = html.Substring(0, headEnd.Index);
            }
            html = ScriptStyleRegex.Replace(html, "");

            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match tag in MetaTagRegex.Matches(html))
            {
                var attributes = ParseAttributes(tag.Groups[1].Value);
                var key = attributes.GetValueOrDefault("property") ?? attributes.GetValueOrDefault("name") ?? attributes.GetValueOrDefault("itemprop");
                if (key != null && attributes.TryGetValue("content", out var content))
                {
                    var trimmed = key.Trim();
                    if (trimmed.Length > 0 && !meta.ContainsKey(trimmed))
                    {
                        meta[trimmed] = content;
                    }
                }
            }

            string? canonical = null;
            foreach (Match tag in LinkTagRegex.Matches(html))
            {
                var attributes = ParseAttributes(tag.Groups[1].Value);
                if (attributes.TryGetValue("rel", out var rel) && rel.Trim().Equals("canonical", StringComparison.OrdinalIgnoreCase)
                    && attributes.TryGetValue("href", out var href))
                {
                    canonical = href;
                    break;
                }
            }

            string? Pick(params string[] keys)
            {
                foreach (var key in keys)
                {
                    if (meta.TryGetValue(key, out var value))
                    {
                        var decoded = Clean(value);
                        if (!string.IsNullOrEmpty(decoded)) return decoded;
                    }
                }
                return null;
            }

            var title = Pick("og:title", "twitter:title");
            if (title == null)
            {
                var titleMatch = TitleRegex.Match(html);
                if (titleMatch.Success)
                {
                    title = Clean(titleMatch.Groups[1].Value);
                    if (title.Length == 0) title = null;
                }
            }

            var description = Pick("og:description", "twitter:description", "description");
            var url = Pick("og:url") ?? (canonical == null ? null : Clean(canonical));
            var image = Pick("og:image", "og:image:url", "og:image:secure_url", "twitter:image", "twitter:image:src");

            return new OpenGraphInfo(title, description, Absolute(url, baseUri), Absolute(image, baseUri));
        }

        private static Dictionary<string, string> ParseAttributes(string text)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in AttributeRegex.Matches(text))
            {
                var value = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value;
                result.TryAdd(m.Groups[1].Value, value);
            }
            return result;
        }

        private static string Clean(string value) => Regex.Replace(WebUtility.HtmlDecode(value), @"\s+", " ").Trim();

        private static string? Absolute(string? value, Uri? baseUri)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (Uri.TryCreate(value, UriKind.Absolute, out var abs))
            {
                return abs.Scheme is "http" or "https" ? abs.ToString() : null;
            }
            if (baseUri != null && Uri.TryCreate(baseUri, value, out var rel) && rel.Scheme is "http" or "https")
            {
                return rel.ToString();
            }
            return null;
        }

        // ------------------------------------------------------------------------------------------ fetching

        /// <summary>
        /// Baileys <c>getUrlInfo</c>: fetches <paramref name="text"/> (an URL), reads its Open Graph data and builds the thumbnail. Returns null when the
        /// page cannot be fetched, is not HTML or has no title. A failing thumbnail only drops the thumbnail.
        /// </summary>
        public static async Task<WAUrlInfo?> GetUrlInfoAsync(string text, LinkPreviewOptions? opts = null, HttpClient? client = null, CancellationToken ct = default)
        {
            opts ??= new LinkPreviewOptions();
            client ??= SharedClient;

            var previewLink = text;
            if (!previewLink.StartsWith("https://", StringComparison.Ordinal) && !previewLink.StartsWith("http://", StringComparison.Ordinal))
            {
                previewLink = "https://" + previewLink;
            }
            if (!Uri.TryCreate(previewLink, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                return null;
            }

            try
            {
                var page = await FetchHtmlAsync(client, uri, opts, ct).ConfigureAwait(false);
                if (page == null)
                {
                    return null;
                }

                var og = ParseOpenGraph(page.Value.Html, page.Value.FinalUri);
                if (string.IsNullOrEmpty(og.Title))
                {
                    return null;
                }

                var info = new WAUrlInfo
                {
                    CanonicalUrl = og.Url ?? page.Value.FinalUri.ToString(),
                    MatchedText = text,
                    Title = og.Title,
                    Description = og.Description,
                    OriginalThumbnailUrl = og.ImageUrl,
                };

                if (og.ImageUrl != null)
                {
                    try
                    {
                        await AddThumbnailAsync(client, info, og.ImageUrl, opts, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        opts.Logger?.Debug($"error in generating thumbnail for {previewLink}: {ex.Message}");
                    }
                }

                return info;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                opts.Logger?.Debug($"link preview failed for {previewLink}: {ex.Message}");
                return null;
            }
        }

        private static async Task AddThumbnailAsync(HttpClient client, WAUrlInfo info, string imageUrl, LinkPreviewOptions opts, CancellationToken ct)
        {
            var bytes = await FetchBytesAsync(client, new Uri(imageUrl), opts, ct).ConfigureAwait(false);
            if (bytes == null)
            {
                return;
            }

            var thumb = ImageThumbnailUtil.ExtractImageThumb(bytes, opts.ThumbnailWidth);
            info.JpegThumbnail = thumb.Buffer;

            if (opts.UploadImage == null)
            {
                return;
            }

            // high quality: upload the original image as 'thumbnail-link' like prepareWAMessageMedia(... mediaTypeOverride: 'thumbnail-link')
            try
            {
                using var encrypted = await MediaMessageUtil.EncryptedStreamAsync(new MemoryStream(bytes), "thumbnail-link", ct: ct).ConfigureAwait(false);
                var uploaded = await opts.UploadImage(encrypted.EncWriteStream, new MediaUploadOptions
                {
                    FileEncSha256B64 = Convert.ToBase64String(encrypted.FileEncSha256),
                    MediaType = "thumbnail-link",
                    TimeOutMs = (ulong)opts.FetchTimeoutMs,
                }).ConfigureAwait(false);

                info.HighQualityThumbnail = new Message.Types.ImageMessage
                {
                    Url = uploaded.Url ?? "",
                    DirectPath = uploaded.DirectPath ?? "",
                    Mimetype = ImageThumbnailUtil.SniffMimetype(bytes),
                    MediaKey = Google.Protobuf.ByteString.CopyFrom(encrypted.MediaKey),
                    MediaKeyTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    FileSha256 = Google.Protobuf.ByteString.CopyFrom(encrypted.FileSha256),
                    FileEncSha256 = Google.Protobuf.ByteString.CopyFrom(encrypted.FileEncSha256),
                    FileLength = encrypted.FileLength,
                    Width = (uint)thumb.Width,
                    Height = (uint)thumb.Height,
                    JpegThumbnail = Google.Protobuf.ByteString.CopyFrom(thumb.Buffer),
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // deviation from Baileys (which drops the whole preview): keep the low quality preview
                opts.Logger?.Debug($"high quality link preview upload failed: {ex.Message}");
            }
        }

        private static async Task<(string Html, Uri FinalUri)?> FetchHtmlAsync(HttpClient client, Uri uri, LinkPreviewOptions opts, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(opts.FetchTimeoutMs);

            var (response, finalUri) = await SendFollowingRedirectsAsync(client, uri, opts, sameHostOnly: true, "text/html,application/xhtml+xml;q=0.9,*/*;q=0.5", cts.Token).ConfigureAwait(false);
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (mediaType != null && !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) && !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var bytes = await ReadCappedAsync(response, opts.MaxHtmlBytes, truncate: true, cts.Token).ConfigureAwait(false);
                if (bytes == null)
                {
                    return null;
                }

                var encoding = Encoding.UTF8;
                var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"', '\'', ' ');
                if (!string.IsNullOrEmpty(charset))
                {
                    try { encoding = Encoding.GetEncoding(charset); } catch (ArgumentException) { }
                }

                return (encoding.GetString(bytes), finalUri);
            }
        }

        private static async Task<byte[]?> FetchBytesAsync(HttpClient client, Uri uri, LinkPreviewOptions opts, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(opts.FetchTimeoutMs);

            var (response, _) = await SendFollowingRedirectsAsync(client, uri, opts, sameHostOnly: false, "image/*,*/*;q=0.5", cts.Token).ConfigureAwait(false);
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }
                return await ReadCappedAsync(response, opts.MaxImageBytes, truncate: false, cts.Token).ConfigureAwait(false);
            }
        }

        /// <summary>Reads at most <paramref name="max"/> bytes; beyond that returns the first <paramref name="max"/> bytes (<paramref name="truncate"/>) or null.</summary>
        private static async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, int max, bool truncate, CancellationToken ct)
        {
            if (!truncate && response.Content.Headers.ContentLength > max)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (buffer.Length < max)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, max - buffer.Length)), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return buffer.ToArray();
                }
                buffer.Write(chunk, 0, read);
            }

            // reached the cap: more data may follow
            var probe = await stream.ReadAsync(chunk.AsMemory(0, 1), ct).ConfigureAwait(false);
            return probe == 0 || truncate ? buffer.ToArray() : null;
        }

        /// <summary>GET with manual redirects. With <paramref name="sameHostOnly"/> a redirect to another host ends the fetch (Baileys <c>handleRedirects</c>).</summary>
        private static async Task<(HttpResponseMessage Response, Uri FinalUri)> SendFollowingRedirectsAsync(HttpClient client, Uri uri, LinkPreviewOptions opts,
            bool sameHostOnly, string accept, CancellationToken ct)
        {
            var current = uri;
            for (var redirects = 0; ; redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Accept", accept);
                request.Headers.TryAddWithoutValidation("Accept-Language", "en");
                if (opts.Headers != null)
                {
                    foreach (var header in opts.Headers)
                    {
                        request.Headers.Remove(header.Key);
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }

                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status is >= 300 and < 400 && response.Headers.Location != null && redirects < opts.MaxRedirects)
                {
                    var next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(current, response.Headers.Location);
                    if (next.Scheme is "http" or "https" && (!sameHostOnly || IsSameSite(current, next)))
                    {
                        response.Dispose();
                        current = next;
                        continue;
                    }
                }

                return (response, current);
            }
        }

        private static bool IsSameSite(Uri a, Uri b)
        {
            var ha = a.Host;
            var hb = b.Host;
            return string.Equals(ha, hb, StringComparison.OrdinalIgnoreCase)
                || string.Equals("www." + ha, hb, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ha, "www." + hb, StringComparison.OrdinalIgnoreCase);
        }
    }
}
