using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Proto;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Streaming encrypt / decrypt, host fallback upload, ranged download and the media retry request (Baileys messages-media.ts).</summary>
    public class MediaStreamingTests
    {
        private static readonly byte[] MediaKey = Pattern(32, 21);

        private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            public List<HttpRequestMessage> Requests { get; } = new();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                lock (Requests) Requests.Add(request);
                return respond(request);
            }
        }

        /// <summary>Returns at most a few bytes per read, to exercise the block / MAC carry logic.</summary>
        private sealed class TrickleStream(byte[] data, int max) : Stream
        {
            private int position;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                var n = Math.Min(Math.Min(count, max), data.Length - position);
                Array.Copy(data, position, buffer, offset, n);
                position += n;
                return n;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>The previous whole-buffer construction: file = AES-CBC(plain) || HMAC-SHA256(macKey, iv || cipher)[0..10].</summary>
        private static byte[] ReferenceEncrypt(byte[] plain, string mediaType, byte[] mediaKey)
        {
            var keys = MediaMessageUtil.GetMediaKeys(mediaKey, mediaType);
            using var aes = Aes.Create();
            aes.Key = keys.CipherKey;
            var cipher = aes.EncryptCbc(plain, keys.IV, PaddingMode.PKCS7);
            var mac = HMACSHA256.HashData(keys.MacKey, keys.IV.Concat(cipher).ToArray()).AsSpan(0, 10).ToArray();
            return cipher.Concat(mac).ToArray();
        }

        private static readonly int[] Sizes = [0, 1, 15, 16, 17, 31, 32, 1000, 65535, 65536, 65537, (1 << 20) + 3, 3_000_001];

        private static async Task<byte[]> ReadAll(Stream s)
        {
            using var ms = new MemoryStream();
            await s.CopyToAsync(ms);
            return ms.ToArray();
        }

        // ---------------------------------------------------------------------------------------- encrypt

        [Test]
        public async Task EncryptedStream_IsByteIdenticalToTheWholeBufferEncrypt()
        {
            foreach (var size in Sizes)
            {
                var plain = Pattern(size, size + 1);
                var expected = ReferenceEncrypt(plain, "Image", MediaKey);

                using var result = await MediaMessageUtil.EncryptedStreamAsync(new MemoryStream(plain), "Image", MediaKey);

                Assert.That(result.EncWriteStream.Position, Is.EqualTo(0), $"size {size}");
                var actual = await ReadAll(result.EncWriteStream);
                Assert.That(actual, Is.EqualTo(expected), $"size {size}");
                Assert.That(result.FileSha256, Is.EqualTo(SHA256.HashData(plain)), $"size {size}");
                Assert.That(result.FileEncSha256, Is.EqualTo(SHA256.HashData(expected)), $"size {size}");
                Assert.That(result.Mac, Is.EqualTo(expected[^10..]), $"size {size}");
                Assert.That(result.FileLength, Is.EqualTo((ulong)size), $"size {size}");
                Assert.That(result.MediaKey, Is.EqualTo(MediaKey));
            }
        }

        [Test]
        public async Task EncryptedStream_FromAStreamThatReadsInTinyPieces_IsIdentical()
        {
            var plain = Pattern(1000, 3);
            using var result = await MediaMessageUtil.EncryptedStreamAsync(new TrickleStream(plain, 7), "Video", MediaKey);
            Assert.That(await ReadAll(result.EncWriteStream), Is.EqualTo(ReferenceEncrypt(plain, "Video", MediaKey)));
        }

        [Test]
        public async Task EncryptedStream_RewindsASeekableSource_AndGeneratesARandomKeyByDefault()
        {
            var source = new MemoryStream(Pattern(100, 5));
            source.Position = 50;
            using var a = await MediaMessageUtil.EncryptedStreamAsync(source, "Image");
            using var b = await MediaMessageUtil.EncryptedStreamAsync(source, "Image");

            Assert.That(a.FileLength, Is.EqualTo(100UL));
            Assert.That(a.MediaKey, Has.Length.EqualTo(32));
            Assert.That(a.MediaKey, Is.Not.EqualTo(b.MediaKey));
        }

        [Test]
        public async Task EncryptedStream_TempFileIsDeletedOnDispose()
        {
            var result = await MediaMessageUtil.EncryptedStreamAsync(new MemoryStream(Pattern(10)), "Image", MediaKey);
            var path = ((FileStream)result.EncWriteStream).Name;
            Assert.That(File.Exists(path), Is.True);
            result.Dispose();
            Assert.That(File.Exists(path), Is.False);
        }

        // ---------------------------------------------------------------------------------------- decrypt

        [Test]
        public async Task DecryptVerified_RoundTripsEverySize_AlsoWithTinyReads()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "Image");
            foreach (var size in Sizes)
            {
                var plain = Pattern(size, size + 7);
                var file = ReferenceEncrypt(plain, "Image", MediaKey);

                using var output = new MemoryStream();
                await MediaMessageUtil.DecryptVerifiedAsync(new MemoryStream(file), output, keys, SHA256.HashData(file), default);
                Assert.That(output.ToArray(), Is.EqualTo(plain), $"size {size}");

                if (size <= 100_000)
                {
                    using var tiny = new MemoryStream();
                    await MediaMessageUtil.DecryptVerifiedAsync(new TrickleStream(file, 13), tiny, keys, null, default);
                    Assert.That(tiny.ToArray(), Is.EqualTo(plain), $"trickle size {size}");
                }
            }
        }

        [Test]
        public async Task DecryptVerified_TamperedCiphertextOrMac_ThrowsMacMismatch()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "Image");
            var file = ReferenceEncrypt(Pattern(5000, 2), "Image", MediaKey);

            foreach (var index in new[] { 3, file.Length - 1, file.Length - 12 })
            {
                var tampered = (byte[])file.Clone();
                tampered[index] ^= 0x01;
                var ex = Assert.ThrowsAsync<Boom>(() => MediaMessageUtil.DecryptVerifiedAsync(new MemoryStream(tampered), new MemoryStream(), keys, null, default));
                Assert.That(ex!.Message, Does.Contain("MAC"), $"index {index}");
            }
        }

        [Test]
        public void DecryptVerified_WrongFileHashOrTooShort_Throws()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "Image");
            var file = ReferenceEncrypt(Pattern(100), "Image", MediaKey);

            var hash = Assert.ThrowsAsync<Boom>(() => MediaMessageUtil.DecryptVerifiedAsync(new MemoryStream(file), new MemoryStream(), keys, new byte[32], default));
            Assert.That(hash!.Message, Does.Contain("fileEncSha256"));
            var tooShort = Assert.ThrowsAsync<Boom>(() => MediaMessageUtil.DecryptVerifiedAsync(new MemoryStream(new byte[10]), new MemoryStream(), keys, null, default));
            Assert.That(tooShort!.Message, Does.Contain("short"));
        }

        // ---------------------------------------------------------------------------------------- download

        private static HttpClient ServeFile(byte[] file, out FakeHandler handler)
        {
            handler = new FakeHandler(request =>
            {
                var bytes = file;
                var status = HttpStatusCode.OK;
                if (request.Headers.TryGetValues("Range", out var range))
                {
                    var parts = range.First().Replace("bytes=", "").Split('-');
                    var from = int.Parse(parts[0]);
                    var to = parts[1].Length > 0 ? Math.Min(int.Parse(parts[1]), file.Length - 1) : file.Length - 1;
                    bytes = file[from..(to + 1)];
                    status = HttpStatusCode.PartialContent;
                }
                return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) });
            });
            return new HttpClient(handler);
        }

        [Test]
        public async Task Download_StreamsTheVerifiedPlaintextToTheOutput_AndSendsOrigin()
        {
            var plain = Pattern(200_000, 8);
            var file = ReferenceEncrypt(plain, "Image", MediaKey);
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "Image");
            using var client = ServeFile(file, out var handler);

            using var output = new MemoryStream();
            await MediaMessageUtil.DownloadEncryptedContentAsync("https://mmg.whatsapp.net/v/t/x", keys, new MediaDownloadOptions(), output, SHA256.HashData(file), client: client);

            Assert.That(output.ToArray(), Is.EqualTo(plain));
            Assert.That(handler.Requests[0].Headers.Contains("Range"), Is.False);
            Assert.That(handler.Requests[0].Headers.GetValues("Origin").Single(), Is.EqualTo("https://web.whatsapp.com"));
        }

        [Test]
        public async Task Download_WithAMacMismatch_WritesNothingToAStagedOutput()
        {
            var file = ReferenceEncrypt(Pattern(100_000, 8), "Image", MediaKey);
            file[500] ^= 0x01;
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "Image");
            using var client = ServeFile(file, out _);

            using var output = new MemoryStream();
            Assert.ThrowsAsync<Boom>(() => MediaMessageUtil.DownloadEncryptedContentAsync("https://mmg.whatsapp.net/v/t/x", keys, new MediaDownloadOptions(), output, stageOutput: true, client: client));
            Assert.That(output.Length, Is.EqualTo(0));
            await Task.CompletedTask;
        }

        [Test]
        public async Task Download_HttpError_Throws()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "Image");
            using var client = new HttpClient(new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
            Assert.ThrowsAsync<HttpRequestException>(() => MediaMessageUtil.DownloadEncryptedContentAsync("https://x/y", keys, new MediaDownloadOptions(), new MemoryStream(), client: client));
            await Task.CompletedTask;
        }

        [Test]
        public async Task Download_ByteRange_SendsRangeAndReturnsOnlyTheRequestedBytes()
        {
            var plain = Pattern(1000, 11);
            var file = ReferenceEncrypt(plain, "Image", MediaKey);
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "Image");
            using var client = ServeFile(file, out var handler);

            using var output = new MemoryStream();
            await MediaMessageUtil.DownloadEncryptedContentAsync("https://x/y", keys, new MediaDownloadOptions { StartByte = 100, EndByte = 200 }, output, client: client);

            // startChunk = 96 - 16, endChunk = 192 + 16
            Assert.That(handler.Requests[0].Headers.GetValues("Range").Single(), Is.EqualTo("bytes=80-208"));
            Assert.That(output.ToArray(), Is.EqualTo(plain[100..200]));
        }

        [Test]
        public async Task Download_FromAStartByteToTheEnd_ReturnsTheRest()
        {
            var plain = Pattern(1000, 12);
            var file = ReferenceEncrypt(plain, "Image", MediaKey);
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "Image");
            using var client = ServeFile(file, out var handler);

            using var output = new MemoryStream();
            await MediaMessageUtil.DownloadEncryptedContentAsync("https://x/y", keys, new MediaDownloadOptions { StartByte = 100 }, output, client: client);

            Assert.That(handler.Requests[0].Headers.GetValues("Range").Single(), Is.EqualTo("bytes=80-"));
            Assert.That(output.ToArray(), Is.EqualTo(plain[100..]));
        }

        // ---------------------------------------------------------------------------------------- upload

        private static MediaConnInfo Conn(params (string host, long max)[] hosts) => new()
        {
            Auth = "auth/token+1",
            Ttl = 300,
            FetchDate = DateTime.Now,
            Hosts = hosts.Select(h => new MediaHost { HostName = h.host, MaxContentLengthBytes = h.max }).ToArray(),
        };

        private static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        [Test]
        public async Task Upload_FallsBackToTheNextHost_StreamsTheBody_AndRefreshesTheConnection()
        {
            var body = Pattern(300_000, 4);
            var conn = Conn(("h1.example", 0), ("h2.example", 0), ("h3.example", 0));
            var refreshes = new List<bool>();
            var received = new List<byte[]>();
            var handler = new FakeHandler(async request =>
            {
                received.Add(await request.Content!.ReadAsByteArrayAsync());
                return request.RequestUri!.Host switch
                {
                    "h1.example" => throw new HttpRequestException("connection refused"),
                    "h2.example" => Json(HttpStatusCode.InternalServerError, "{}"),
                    _ => Json(HttpStatusCode.OK, "{\"url\":\"https://mmg/x\",\"direct_path\":\"/v/t/x\"}"),
                };
            });

            using var stream = new MemoryStream(body);
            var result = await MediaMessageUtil.GetWAUploadToServer(new SocketConfig(), stream,
                new MediaUploadOptions { MediaType = "Image", FileEncSha256B64 = "a+b/c==" },
                refresh => { refreshes.Add(refresh); return Task.FromResult(conn); }, new HttpClient(handler));

            Assert.That(result.DirectPath, Is.EqualTo("/v/t/x"));
            Assert.That(handler.Requests.Select(r => r.RequestUri!.Host), Is.EqualTo(new[] { "h1.example", "h2.example", "h3.example" }));
            Assert.That(received.All(b => b.SequenceEqual(body)), Is.True, "every host receives the whole body");
            Assert.That(handler.Requests[2].RequestUri!.AbsoluteUri, Is.EqualTo("https://h3.example/mms/image/a-b_c?auth=auth%2Ftoken%2B1&token=a-b_c"));
            Assert.That(handler.Requests[2].Headers.GetValues("Origin").Single(), Is.EqualTo("https://web.whatsapp.com"));
            Assert.That(handler.Requests[2].Content!.Headers.ContentType!.MediaType, Is.EqualTo("application/octet-stream"));
            Assert.That(stream.CanRead, Is.True, "the caller's stream stays open");
            Assert.That(refreshes, Is.EqualTo(new[] { false, true }), "the failed response refreshes the media connection once");
        }

        [Test]
        public async Task Upload_CustomHostsAreTriedFirst_AndTheHostOrderOfTheConnectionIsKept()
        {
            var conn = Conn(("first.example", 0), ("second.example", 0));
            var handler = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, "{\"direct_path\":\"/p\"}")));
            var config = new SocketConfig { CustomUploadHosts = ["custom.example"] };

            await MediaMessageUtil.GetWAUploadToServer(config, new MemoryStream(new byte[10]), new MediaUploadOptions { MediaType = "Image", FileEncSha256B64 = "x" },
                _ => Task.FromResult(conn), new HttpClient(handler));
            Assert.That(handler.Requests.Single().RequestUri!.Host, Is.EqualTo("custom.example"));

            Assert.That(conn.Hosts.Select(h => h.HostName), Is.EqualTo(new[] { "first.example", "second.example" }), "the shared host list is not reordered");
        }

        [Test]
        public async Task Upload_SkipsHostsThatCannotTakeTheBody_AndFailsWith500AfterAllHosts()
        {
            var handler = new FakeHandler(_ => Task.FromResult(Json(HttpStatusCode.BadGateway, "{}")));
            var conn = Conn(("small.example", 5), ("big.example", 0));

            var ex = Assert.ThrowsAsync<Boom>(() => MediaMessageUtil.GetWAUploadToServer(new SocketConfig(), new MemoryStream(new byte[100]),
                new MediaUploadOptions { MediaType = "Image", FileEncSha256B64 = "x" }, _ => Task.FromResult(conn), new HttpClient(handler)));

            Assert.That(ex!.Message, Does.Contain("all hosts"));
            Assert.That(handler.Requests.Select(r => r.RequestUri!.Host), Is.EqualTo(new[] { "big.example" }), "the too-small host is skipped without a request");
            await Task.CompletedTask;
        }

        [Test]
        public async Task Upload_EncryptedFileEndToEnd_UploadsTheCiphertextWithTheMac()
        {
            var plain = Pattern(70_000, 9);
            using var enc = await MediaMessageUtil.EncryptedStreamAsync(new MemoryStream(plain), "Image", MediaKey);
            byte[]? sent = null;
            var handler = new FakeHandler(async request =>
            {
                sent = await request.Content!.ReadAsByteArrayAsync();
                Assert.That(request.Content.Headers.ContentLength, Is.EqualTo(enc.EncWriteStream.Length));
                return Json(HttpStatusCode.OK, "{\"url\":\"u\",\"direct_path\":\"/d\"}");
            });

            await MediaMessageUtil.GetWAUploadToServer(new SocketConfig(), enc.EncWriteStream,
                new MediaUploadOptions { MediaType = "Image", FileEncSha256B64 = Convert.ToBase64String(enc.FileEncSha256) },
                _ => Task.FromResult(Conn(("h.example", 0))), new HttpClient(handler));

            Assert.That(sent, Is.EqualTo(ReferenceEncrypt(plain, "Image", MediaKey)));
        }

        // ---------------------------------------------------------------------------------------- media retry

        [Test]
        public void MediaRetryRequest_HasTheBaileysShape_AndTheEncryptedReceiptDecrypts()
        {
            var key = new MessageKey { Id = "3EB0ABCDEF", RemoteJid = "1234@g.us", FromMe = false, Participant = "5551@s.whatsapp.net" };
            var iv = Pattern(12, 4);

            var node = MediaRetryUtil.EncryptMediaRetryRequest(key, MediaKey, "27820000000:5@s.whatsapp.net", iv);

            Assert.That(node.tag, Is.EqualTo("receipt"));
            Assert.That(node.attrs, Is.EqualTo(new Dictionary<string, string>
            {
                ["id"] = "3EB0ABCDEF",
                ["to"] = "27820000000@s.whatsapp.net",
                ["type"] = "server-error",
            }));
            var children = (BinaryNode[])node.content;
            Assert.That(children.Select(c => c.tag), Is.EqualTo(new[] { "encrypt", "rmr" }));
            Assert.That(children[1].attrs, Is.EqualTo(new Dictionary<string, string>
            {
                ["jid"] = "1234@g.us",
                ["from_me"] = "false",
                ["participant"] = "5551@s.whatsapp.net",
            }));

            var encrypt = (BinaryNode[])children[0].content;
            Assert.That(encrypt.Select(c => c.tag), Is.EqualTo(new[] { "enc_p", "enc_iv" }));
            Assert.That((byte[])encrypt[1].content, Is.EqualTo(iv));

            var retryKey = CryptoUtils.HKDF(MediaKey, 32, [], Encoding.UTF8.GetBytes("WhatsApp Media Retry Notification"));
            var plaintext = CryptoUtils.DecryptAESGCM((byte[])encrypt[0].content, retryKey, iv, Encoding.UTF8.GetBytes("3EB0ABCDEF"));
            Assert.That(ServerErrorReceipt.Parser.ParseFrom(plaintext).StanzaId, Is.EqualTo("3EB0ABCDEF"));
        }

        [Test]
        public void MediaRetryRequest_OwnMessageWithoutParticipant_OmitsTheParticipantAttribute()
        {
            var key = new MessageKey { Id = "ID1", RemoteJid = "1@s.whatsapp.net", FromMe = true };
            var node = MediaRetryUtil.EncryptMediaRetryRequest(key, MediaKey, "2@s.whatsapp.net");

            var rmr = ((BinaryNode[])node.content)[1];
            Assert.That(rmr.attrs["from_me"], Is.EqualTo("true"));
            Assert.That(rmr.attrs.ContainsKey("participant"), Is.False);
        }

        [Test]
        public void MediaRetryNotification_DecodeAndDecryptRoundTrip()
        {
            var notification = new MediaRetryNotification { StanzaId = "ID9", DirectPath = "/v/t/new", Result = MediaRetryNotification.Types.ResultType.Success };
            var iv = Pattern(12, 6);
            var retryKey = CryptoUtils.HKDF(MediaKey, 32, [], Encoding.UTF8.GetBytes("WhatsApp Media Retry Notification"));
            var ciphertext = CryptoUtils.EncryptAESGCM(Google.Protobuf.MessageExtensions.ToByteArray(notification), retryKey, iv, Encoding.UTF8.GetBytes("ID9"));

            var node = new BinaryNode("notification")
            {
                attrs = { { "id", "ID9" }, { "type", "mediaretry" } },
                content = new BinaryNode[]
                {
                    new BinaryNode("rmr") { attrs = { { "jid", "1@s.whatsapp.net" }, { "from_me", "true" } } },
                    new BinaryNode("encrypt") { content = new BinaryNode[] { new BinaryNode("enc_p", ciphertext), new BinaryNode("enc_iv", iv) } },
                },
            };

            var decoded = MediaRetryUtil.DecodeMediaRetryNode(node);
            Assert.That(decoded.Key.Id, Is.EqualTo("ID9"));
            Assert.That(decoded.Key.FromMe, Is.True);
            Assert.That(decoded.Error, Is.Null);

            var media = MediaRetryUtil.DecryptMediaRetryData(decoded.Media.CipherText, decoded.Media.IV, MediaKey, "ID9");
            Assert.That(media.DirectPath, Is.EqualTo("/v/t/new"));
            Assert.That(media.Result, Is.EqualTo(MediaRetryNotification.Types.ResultType.Success));
        }

        [TestCase("2", 404)]
        [TestCase("3", 412)]
        [TestCase("0", 418)]
        public void MediaRetryNotification_ErrorNode_MapsTheStatusCode(string code, int status)
        {
            var node = new BinaryNode("notification")
            {
                attrs = { { "id", "ID9" } },
                content = new BinaryNode[]
                {
                    new BinaryNode("rmr") { attrs = { { "jid", "1@s.whatsapp.net" }, { "from_me", "false" } } },
                    new BinaryNode("error") { attrs = { { "code", code } } },
                },
            };

            var decoded = MediaRetryUtil.DecodeMediaRetryNode(node);
            Assert.That(decoded.Error, Is.Not.Null);
            Assert.That(decoded.Error!.Data?.StatusCode, Is.EqualTo(status));
        }

        [Test]
        public void AssertMediaContent_FindsTheMediaKey_AndUpdatesTheLocation()
        {
            var message = new Message { ImageMessage = new Message.Types.ImageMessage { MediaKey = Google.Protobuf.ByteString.CopyFrom(MediaKey), DirectPath = "/old" } };

            var content = MediaRetryUtil.AssertMediaContent(message);
            content.SetDirectPath("/new", "https://mmg.whatsapp.net/new");

            Assert.That(content.MediaKey, Is.EqualTo(MediaKey));
            Assert.That(message.ImageMessage.DirectPath, Is.EqualTo("/new"));
            Assert.That(message.ImageMessage.Url, Is.EqualTo("https://mmg.whatsapp.net/new"));
            Assert.Throws<Boom>(() => MediaRetryUtil.AssertMediaContent(new Message { Conversation = "hi" }));
        }
    }
}
