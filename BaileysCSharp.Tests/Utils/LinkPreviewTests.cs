using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Media;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using BaileysCSharp.Core.Utils;
using Proto;
using SkiaSharp;
using System.Net;
using System.Text;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Link preview: Open Graph parsing, fetching with a fake HTTP layer, and the extended text message fields (Baileys link-preview.ts / messages.ts).</summary>
    public class LinkPreviewTests
    {
        private const string Page = """
            <!DOCTYPE html>
            <html><head>
            <!-- <meta property="og:title" content="commented out"> -->
            <title>Fallback &amp; title</title>
            <meta charset="utf-8">
            <meta property="og:title" content="The &quot;Great&quot; Post &amp; more">
            <meta property='og:description' content='A  long
               description'>
            <meta property="og:image" content="/img/cover.png">
            <meta name="description" content="meta description">
            <link rel="canonical" href="https://example.com/canonical">
            <script>var x = '<meta property="og:title" content="from script">';</script>
            </head><body><meta property="og:title" content="in the body"></body></html>
            """;

        private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
        {
            public List<Uri> Requests { get; } = new();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                lock (Requests) Requests.Add(request.RequestUri!);
                return Task.FromResult(respond(request));
            }
        }

        // the address check needs no real DNS: every name resolves to a public address
        private static readonly Func<string, CancellationToken, Task<IPAddress[]>> FakeDns = (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") });

        private static LinkPreviewOptions Public() => new() { ResolveHost = FakeDns };

        private static HttpResponseMessage Html(string html, string contentType = "text/html; charset=utf-8")
            => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(html)) { Headers = { { "Content-Type", contentType } } } };

        private static byte[] Png(int width, int height)
        {
            using var bitmap = new SKBitmap(width, height);
            bitmap.Erase(SKColors.CornflowerBlue);
            using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        private static HttpResponseMessage Image(byte[] png)
            => new(HttpStatusCode.OK) { Content = new ByteArrayContent(png) { Headers = { { "Content-Type", "image/png" } } } };

        // ---------------------------------------------------------------------------------------- parsing

        [Test]
        public void ParseOpenGraph_ReadsTheHeadTags_DecodesEntities_AndIgnoresCommentsScriptsAndBody()
        {
            var og = LinkPreviewUtil.ParseOpenGraph(Page, new Uri("https://example.com/post/1"));

            Assert.That(og.Title, Is.EqualTo("The \"Great\" Post & more"));
            Assert.That(og.Description, Is.EqualTo("A long description"));
            Assert.That(og.ImageUrl, Is.EqualTo("https://example.com/img/cover.png"));
            Assert.That(og.Url, Is.EqualTo("https://example.com/canonical"));
        }

        [Test]
        public void ParseOpenGraph_FallsBackToTwitterAndTitleTagAndDescription()
        {
            var og = LinkPreviewUtil.ParseOpenGraph("""
                <html><head><title> Plain
                 title </title>
                <meta name="twitter:image" content="https://cdn.example.com/a.jpg">
                <meta name="description" content="plain desc"></head></html>
                """);

            Assert.That(og.Title, Is.EqualTo("Plain title"));
            Assert.That(og.Description, Is.EqualTo("plain desc"));
            Assert.That(og.ImageUrl, Is.EqualTo("https://cdn.example.com/a.jpg"));
            Assert.That(og.Url, Is.Null);
        }

        [Test]
        public void ParseOpenGraph_NoTitle_OrUnsafeImageScheme_GivesNothing()
        {
            var og = LinkPreviewUtil.ParseOpenGraph("<html><head><meta property=\"og:image\" content=\"javascript:alert(1)\"></head></html>");
            Assert.That(og.Title, Is.Null);
            Assert.That(og.ImageUrl, Is.Null);
            Assert.That(LinkPreviewUtil.ParseOpenGraph("").Title, Is.Null);
        }

        [TestCase("look at https://example.com/a?b=1 now", "https://example.com/a?b=1")]
        [TestCase("no link here", null)]
        [TestCase("http://insecure.example.com", null)]
        [TestCase("https://user:pw@example.com/", null)]
        public void ExtractUrlFromText_MatchesBaileysUrlRegex(string text, string? expected)
        {
            Assert.That(LinkPreviewUtil.ExtractUrlFromText(text), Is.EqualTo(expected));
        }

        // ---------------------------------------------------------------------------------------- fetching

        [Test]
        public async Task GetUrlInfo_FetchesThePageAndBuildsAScaledJpegThumbnail()
        {
            var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath == "/img/cover.png" ? Image(Png(600, 300)) : Html(Page));
            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/post", new LinkPreviewOptions { ResolveHost = FakeDns, ThumbnailWidth = 192 }, new HttpClient(handler));

            Assert.That(info, Is.Not.Null);
            Assert.That(info!.MatchedText, Is.EqualTo("https://example.com/post"));
            Assert.That(info.Title, Is.EqualTo("The \"Great\" Post & more"));
            Assert.That(info.CanonicalUrl, Is.EqualTo("https://example.com/canonical"));
            Assert.That(info.OriginalThumbnailUrl, Is.EqualTo("https://example.com/img/cover.png"));
            Assert.That(info.HighQualityThumbnail, Is.Null);

            using var thumb = SKBitmap.Decode(info.JpegThumbnail!);
            Assert.That(thumb.Width, Is.EqualTo(192));
            Assert.That(thumb.Height, Is.EqualTo(96));
        }

        [Test]
        public async Task GetUrlInfo_NotHtml_NoTitle_OrHttpError_GivesNoPreview()
        {
            Assert.That(await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/a.png", Public(), new HttpClient(new FakeHandler(_ => Image(Png(2, 2))))), Is.Null);
            Assert.That(await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/", Public(), new HttpClient(new FakeHandler(_ => Html("<html><head></head></html>")))), Is.Null);
            Assert.That(await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/", Public(), new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)))), Is.Null);
            Assert.That(await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/", Public(), new HttpClient(new FakeHandler(_ => throw new HttpRequestException("dns")))), Is.Null);
        }

        [Test]
        public async Task GetUrlInfo_UnreachableImage_KeepsThePreviewWithoutThumbnail()
        {
            var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath == "/img/cover.png" ? new HttpResponseMessage(HttpStatusCode.Forbidden) : Html(Page));
            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/post", Public(), new HttpClient(handler));

            Assert.That(info!.Title, Is.Not.Null);
            Assert.That(info.JpegThumbnail, Is.Null);
        }

        [Test]
        public async Task GetUrlInfo_TimesOut_AfterTheConfiguredTime()
        {
            var handler = new HangingHandler();
            var started = DateTime.UtcNow;
            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/", new LinkPreviewOptions { ResolveHost = FakeDns, FetchTimeoutMs = 200 }, new HttpClient(handler));

            Assert.That(info, Is.Null);
            Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromSeconds(5)));
        }

        private sealed class HangingHandler : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return new HttpResponseMessage();
            }
        }

        [Test]
        public async Task GetUrlInfo_FollowsSameHostRedirects_ButNotRedirectsToAnotherHost()
        {
            var sameHost = new FakeHandler(r => r.RequestUri!.Host == "example.com"
                ? new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("https://www.example.com/final") } }
                : Html("<html><head><title>Final</title></head></html>"));
            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/start", Public(), new HttpClient(sameHost));
            Assert.That(info!.Title, Is.EqualTo("Final"));
            Assert.That(info.CanonicalUrl, Is.EqualTo("https://www.example.com/final"));

            var otherHost = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.test/x") } });
            Assert.That(await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/start", Public(), new HttpClient(otherHost)), Is.Null);
            Assert.That(otherHost.Requests, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task GetUrlInfo_ReadsOnlyUpToTheHtmlSizeCap()
        {
            var big = "<html><head><title>Big</title></head><body>" + new string('x', 200_000) + "</body></html>";
            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/", new LinkPreviewOptions { ResolveHost = FakeDns, MaxHtmlBytes = 1024 }, new HttpClient(new FakeHandler(_ => Html(big))));
            Assert.That(info!.Title, Is.EqualTo("Big"));
        }

        [Test]
        public async Task GetUrlInfo_HighQuality_UploadsTheImageAsThumbnailLink()
        {
            var png = Png(400, 200);
            var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath == "/img/cover.png" ? Image(png) : Html(Page));
            MediaUploadOptions? uploadOptions = null;
            long uploadedLength = 0;
            var options = new LinkPreviewOptions
            {
                ResolveHost = FakeDns,
                ThumbnailWidth = 100,
                UploadImage = async (stream, o) =>
                {
                    uploadOptions = o;
                    uploadedLength = stream.Length;
                    return new MediaUploadResult { Url = "https://mmg.whatsapp.net/t", DirectPath = "/v/t/thumb" };
                },
            };

            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/post", options, new HttpClient(handler));

            var hq = info!.HighQualityThumbnail!;
            Assert.That(uploadOptions!.MediaType, Is.EqualTo("thumbnail-link"));
            Assert.That(hq.DirectPath, Is.EqualTo("/v/t/thumb"));
            Assert.That(hq.MediaKey.Length, Is.EqualTo(32));
            Assert.That(hq.FileSha256.ToByteArray(), Is.EqualTo(System.Security.Cryptography.SHA256.HashData(png)));
            Assert.That(hq.FileEncSha256.Length, Is.EqualTo(32));
            Assert.That(Convert.ToBase64String(hq.FileEncSha256.ToByteArray()), Is.EqualTo(uploadOptions.FileEncSha256B64));
            Assert.That(hq.Width, Is.EqualTo(400u));
            Assert.That(hq.Height, Is.EqualTo(200u));
            Assert.That(hq.MediaKeyTimestamp, Is.GreaterThan(1_700_000_000));
            Assert.That(uploadedLength, Is.GreaterThan(png.Length), "the encrypted image (plus padding and MAC) is uploaded");
            Assert.That(info.JpegThumbnail, Is.Not.Null);
        }

        [Test]
        public async Task GetUrlInfo_HighQualityUploadFailure_KeepsTheLowQualityPreview()
        {
            var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath == "/img/cover.png" ? Image(Png(50, 50)) : Html(Page));
            var options = new LinkPreviewOptions { ResolveHost = FakeDns, UploadImage = (_, _) => throw new InvalidOperationException("upload down") };

            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/post", options, new HttpClient(handler));

            Assert.That(info!.HighQualityThumbnail, Is.Null);
            Assert.That(info.JpegThumbnail, Is.Not.Null);
        }

        // ---------------------------------------------------------------------------------------- message content

        private sealed class TestOptions : BaileysCSharp.Core.Types.Sending.Interfaces.IMessageContentGenerationOptions
        {
            public BaileysCSharp.Core.Logging.ILogger Logger { get; set; } = null!;
            public string? MediaTypeOveride { get; set; }
            public Func<Stream, MediaUploadOptions, Task<MediaUploadResult>> Upload { get; set; } = null!;
            public Func<string, Task<WAUrlInfo?>>? GetUrlInfo { get; set; }
            public ulong? MediaUploadTimeoutMs { get; set; }
            public string? BackgroundColor { get; set; }
            public ulong? Font { get; set; }
        }

        private static TestOptions Options(Func<string, Task<WAUrlInfo?>>? getUrlInfo) => new() { GetUrlInfo = getUrlInfo };

        [Test]
        public async Task TextMessageWithUrl_GetsThePreviewFields_FromTheFirstUrlOnly()
        {
            string? asked = null;
            var info = new WAUrlInfo
            {
                MatchedText = "https://example.com/post",
                Title = "Title",
                Description = "Desc",
                JpegThumbnail = [1, 2, 3],
            };

            var message = await MessageUtil.GenerateWAMessageContent(
                new TextMessageContent { Text = "see https://example.com/post and https://other.example.org" },
                Options(url => { asked = url; return Task.FromResult<WAUrlInfo?>(info); }));

            Assert.That(asked, Is.EqualTo("https://example.com/post"));
            var ext = message.ExtendedTextMessage;
            Assert.That(ext.Text, Is.EqualTo("see https://example.com/post and https://other.example.org"));
            Assert.That(ext.MatchedText, Is.EqualTo("https://example.com/post"));
            Assert.That(ext.Title, Is.EqualTo("Title"));
            Assert.That(ext.Description, Is.EqualTo("Desc"));
            Assert.That(ext.JpegThumbnail.ToByteArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(ext.PreviewType, Is.EqualTo(Message.Types.ExtendedTextMessage.Types.PreviewType.None));
            Assert.That(ext.ThumbnailDirectPath, Is.Empty);
        }

        [Test]
        public async Task TextMessageWithHighQualityPreview_CarriesTheUploadedThumbnailFields()
        {
            var hq = new Message.Types.ImageMessage
            {
                DirectPath = "/v/t/thumb",
                MediaKey = Google.Protobuf.ByteString.CopyFrom(new byte[32]),
                MediaKeyTimestamp = 1_800_000_000,
                Width = 640,
                Height = 480,
                FileSha256 = Google.Protobuf.ByteString.CopyFrom([1]),
                FileEncSha256 = Google.Protobuf.ByteString.CopyFrom([2]),
            };
            var message = await MessageUtil.GenerateWAMessageContent(new TextMessageContent { Text = "https://example.com/post" },
                Options(_ => Task.FromResult<WAUrlInfo?>(new WAUrlInfo { MatchedText = "https://example.com/post", Title = "T", HighQualityThumbnail = hq })));

            var ext = message.ExtendedTextMessage;
            Assert.That(ext.ThumbnailDirectPath, Is.EqualTo("/v/t/thumb"));
            Assert.That(ext.MediaKey.Length, Is.EqualTo(32));
            Assert.That(ext.MediaKeyTimestamp, Is.EqualTo(1_800_000_000));
            Assert.That(ext.ThumbnailWidth, Is.EqualTo(640u));
            Assert.That(ext.ThumbnailHeight, Is.EqualTo(480u));
            Assert.That(ext.ThumbnailSha256.ToByteArray(), Is.EqualTo(new byte[] { 1 }));
            Assert.That(ext.ThumbnailEncSha256.ToByteArray(), Is.EqualTo(new byte[] { 2 }));
        }

        [Test]
        public async Task SuppliedPreview_DisabledPreview_NoUrl_AndNoFetcher_NeverCallTheFetcher()
        {
            var calls = 0;
            Func<string, Task<WAUrlInfo?>> fetcher = _ => { calls++; return Task.FromResult<WAUrlInfo?>(new WAUrlInfo { Title = "fetched" }); };

            var supplied = await MessageUtil.GenerateWAMessageContent(
                new TextMessageContent { Text = "https://example.com", LinkPreview = new WAUrlInfo { MatchedText = "https://example.com", Title = "mine" } }, Options(fetcher));
            Assert.That(supplied.ExtendedTextMessage.Title, Is.EqualTo("mine"));

            var disabled = await MessageUtil.GenerateWAMessageContent(new TextMessageContent { Text = "https://example.com", DisableLinkPreview = true }, Options(fetcher));
            Assert.That(disabled.ExtendedTextMessage.Title, Is.Empty);

            await MessageUtil.GenerateWAMessageContent(new TextMessageContent { Text = "no url" }, Options(fetcher));
            var noFetcher = await MessageUtil.GenerateWAMessageContent(new TextMessageContent { Text = "https://example.com" }, Options(null));
            Assert.That(noFetcher.ExtendedTextMessage.Title, Is.Empty);

            Assert.That(calls, Is.EqualTo(0));
        }

        [Test]
        public async Task FailingFetcher_StillSendsThePlainText()
        {
            var message = await MessageUtil.GenerateWAMessageContent(new TextMessageContent { Text = "https://example.com" },
                Options(_ => throw new InvalidOperationException("boom")));

            Assert.That(message.ExtendedTextMessage.Text, Is.EqualTo("https://example.com"));
            Assert.That(message.ExtendedTextMessage.Title, Is.Empty);
        }
    }
}
