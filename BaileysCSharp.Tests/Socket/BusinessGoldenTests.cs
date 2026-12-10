using System.Text;
using System.Text.Json.Nodes;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types.Business;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// Byte for byte comparison of every business iq against the upstream Baileys (business.ts) nodes encoded by the upstream
    /// <c>WABinary/encode.ts</c>. <c>TestData/business-golden.json</c> was produced by running the unchanged upstream <c>makeBusinessSocket</c> with
    /// a stubbed <c>query</c>/<c>waUploadToServer</c> and encoding the captured nodes (the generator is not part of the repository).
    /// </summary>
    public class BusinessGoldenTests
    {

        private static readonly JsonNode Golden = JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "business-golden.json")))!;

        private const string OwnJid = "27661166902:7@s.whatsapp.net";

        private static string Hex(BinaryNode node) => Convert.ToHexString(BufferWriter.EncodeBinaryNode(node).ToByteArray()).ToLowerInvariant();

        private static void Match(string name, BinaryNode node) => Assert.That(Hex(node), Is.EqualTo(Golden[name]!["nodes"]![0]!["hex"]!.GetValue<string>()), name);

        private static string Norm(string? jid) => JidUtils.JidNormalizedUser(jid);

        private static List<ProductImage> Images(int count) => new[] { "https://mmg.whatsapp.net/v/t62.7118-24/p1.enc?x=1", "https://mmg.whatsapp.net/v/t62.7118-24/p2.enc?x=2" }
            .Take(count).Select(ProductImage.FromUrl).ToList();

        [Test]
        public void GetCatalog()
        {
            Match("getCatalogDefault", BusinessSocket.BuildGetCatalogNode(Norm(OwnJid), null, null));
            Match("getCatalogOwnJidLimitCursor", BusinessSocket.BuildGetCatalogNode(Norm("15551234567@s.whatsapp.net"), 25, "abcDEF123cursor"));
            Match("getCatalogCursorHexLike", BusinessSocket.BuildGetCatalogNode(Norm("15551234567:3@s.whatsapp.net"), 5, "abcdef0123"));
        }

        [Test]
        public void GetCollections()
        {
            Match("getCollectionsDefault", BusinessSocket.BuildGetCollectionsNode(Norm(OwnJid), 51));
            Match("getCollectionsOther", BusinessSocket.BuildGetCollectionsNode(Norm("15551234567@s.whatsapp.net"), 20));
        }

        [Test]
        public void GetOrderDetails() => Match("getOrderDetails", BusinessSocket.BuildGetOrderDetailsNode("1234567890123", "dG9rZW4tYmFzZTY0Cg=="));

        [Test]
        public void ProductCreate()
        {
            Match("productCreate", BusinessSocket.BuildProductEditNode("product_catalog_add", BusinessUtils.ToProductNode(null, new ProductCreate
            {
                Name = "Widget", Description = "A fine widget", RetailerId = "SKU-001", Images = Images(2), Price = 12990, Currency = "ZAR", OriginCountryCode = "ZA", Url = "https://example.com", IsHidden = false,
            })));
            Match("productCreateNoCountry", BusinessSocket.BuildProductEditNode("product_catalog_add", BusinessUtils.ToProductNode(null, new ProductCreate
            {
                Name = "Plain", Description = "d", Images = Images(2), Price = 500, Currency = "USD", IsHidden = false,
            })));
            Match("productCreateHidden", BusinessSocket.BuildProductEditNode("product_catalog_add", BusinessUtils.ToProductNode(null, new ProductCreate
            {
                Name = "Hid", Description = "d", Images = new(), Price = 1.5m, Currency = "EUR", IsHidden = true, OriginCountryCode = "DE",
            })));
        }

        [Test]
        public void ProductUpdate()
        {
            Match("productUpdate", BusinessSocket.BuildProductEditNode("product_catalog_edit", BusinessUtils.ToProductNode("9876543210", new ProductUpdate
            {
                Name = "Widget 2", Images = Images(1), Price = 100, IsHidden = false,
            })));
            Match("productUpdateMinimal", BusinessSocket.BuildProductEditNode("product_catalog_edit", BusinessUtils.ToProductNode("55", new ProductUpdate
            {
                Images = new(), Description = "new desc",
            })));
        }

        [Test]
        public void ProductDelete() => Match("productDelete", BusinessSocket.BuildProductDeleteNode(new[] { "123", "456789" }));

        [Test]
        public void UpdateBusinessProfile()
        {
            Match("updateBusinessProfileFull", BusinessSocket.BuildUpdateBusinessProfileNode(new UpdateBusinessProfileProps
            {
                Address = "1 Main St", Email = "a@b.co", Description = "We sell", Websites = new() { "https://a.example", "https://b.example" },
                Hours = new BusinessHoursUpdate
                {
                    Timezone = "Africa/Johannesburg",
                    Days = new()
                    {
                        new HoursDay { Day = BusinessDayOfWeek.Mon, Mode = BusinessHoursMode.SpecificHours, OpenTimeInMinutes = "540", CloseTimeInMinutes = "1020" },
                        new HoursDay { Day = BusinessDayOfWeek.Sun, Mode = BusinessHoursMode.Open24h },
                        new HoursDay { Day = BusinessDayOfWeek.Sat, Mode = BusinessHoursMode.AppointmentOnly },
                    },
                },
            }));
            Match("updateBusinessProfileEmailOnly", BusinessSocket.BuildUpdateBusinessProfileNode(new UpdateBusinessProfileProps { Email = "x@y.z" }));
            Match("updateBusinessProfileEmpty", BusinessSocket.BuildUpdateBusinessProfileNode(new UpdateBusinessProfileProps()));
        }

        [Test]
        public void CoverPhoto()
        {
            Match("updateCoverPhoto", BusinessSocket.BuildUpdateCoverPhotoNode(123456789012, "hmacvalue", 1700000000));
            Match("removeCoverPhoto", BusinessSocket.BuildRemoveCoverPhotoNode("987654"));
        }

        [Test]
        public async Task ProductImageUploadMatchesUpstream()
        {
            var expected = Golden["imageUpload"]!;
            var uploads = new List<MediaUploadOptions>();
            var images = await BusinessUtils.UploadingNecessaryImages(new[]
            {
                ProductImage.FromUrl("https://mmg.whatsapp.net/a.enc"),
                ProductImage.FromBytes(Encoding.UTF8.GetBytes("imgbytes")),
            }, (_, options) =>
            {
                uploads.Add(options);
                return Task.FromResult<MediaUploadResult?>(new MediaUploadResult { DirectPath = "/v/t62.7118-24/abc_def?ccb=1" });
            });

            Assert.That(images.Select(i => i.Url), Is.EqualTo(expected["images"]!.AsArray().Select(i => i!["url"]!.GetValue<string>())));
            Assert.That(uploads, Has.Count.EqualTo(1));
            Assert.That(uploads[0].MediaType, Is.EqualTo(expected["uploads"]![0]!["mediaType"]!.GetValue<string>()));
            Assert.That(uploads[0].FileEncSha256B64, Is.EqualTo(expected["uploads"]![0]!["fileEncSha256B64"]!.GetValue<string>()));
            Assert.That(uploads[0].TimeOutMs, Is.EqualTo(30000UL));
        }
    }
}

namespace BaileysCSharp.Tests.Socket
{
    using BaileysCSharp.Core.Auth;
    using BaileysCSharp.Core.Logging;
    using BaileysCSharp.Core.Signal;
    using BaileysCSharp.Core.Types;
    using BaileysCSharp.Core.Types.Chats;
    using BaileysCSharp.Core.Types.Sending;
    using BaileysCSharp.Core.Types.Sending.Interactive;
    using BaileysCSharp.Tests.Signal;

    /// <summary>
    /// The stanza a business account sends for a list and a native flow buttons message. Upstream has no business-sender specific code in
    /// <c>messages-send.ts</c>: the stanza is the one every sender gets (<c>getMessageType</c>, <c>mediatype</c> on the <c>enc</c>, the
    /// <c>biz</c> node of <c>getBizNodeForMessage</c> after the participants). The golden skeleton (<c>business-golden.json</c>, <c>stanzas</c>) is the
    /// upstream stanza with the ciphertext removed; the encrypted payloads are emptied before comparing.
    /// </summary>
    public class BusinessStanzaGoldenTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };
        private static readonly JsonNode Golden = JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "business-golden.json")))!;

        private const string MePn = "27661166902:7@s.whatsapp.net";
        private const string MeLid = "230730592460804:7@lid";
        private const string Peer = "150641817182376@lid";

        private sealed class TestSocket : WASocket
        {
            public TestSocket(SocketConfig config) : base(config) { }
            public Task Inject(string jid, Party party) => Repository.InjectE2ESessionAsync(jid, party.Bundle());
        }

        private static BinaryNode Skeleton(BinaryNode node, string id)
        {
            var copy = new BinaryNode { tag = node.tag, attrs = new Dictionary<string, string>(node.attrs) };
            if (copy.tag == "message") copy.attrs["id"] = id;
            copy.content = node.content switch
            {
                BinaryNode[] children => children.Where(c => c.tag != "device-identity").Select(c => Skeleton(c, id)).ToArray(),
                byte[] => new byte[0],
                var other => other,
            };
            return copy;
        }

        private static string Dump(BinaryNode n) => n.tag + "[" + string.Join(",", n.attrs.Select(a => a.Key + "=" + a.Value)) + "]" + (n.content is BinaryNode[] c ? "(" + string.Join(" ", c.Select(Dump)) + ")" : "");

        private async Task<string> SendAndCapture(IAnyMessageContent content)
        {
            var transport = new FakeTransport();
            var server = new FakeWaServer(transport);
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.Me = new ContactModel { ID = MePn, LID = MeLid };
            creds.Account = new BaileysCSharp.Core.Auth.Account { Details = [1], AccountSignature = [2], AccountSignatureKey = [3], DeviceSignature = [4] };
            var config = new SocketConfig
            {
                SessionName = "bizstanza-" + Guid.NewGuid().ToString("N"),
                Auth = new AuthenticationState { Creds = creds, Keys = new InMemorySignalKeyStore() },
                Logger = Quiet,
                TransportFactory = () => transport,
                NoiseCertificateRoot = server.Root,
            };
            using var socket = new TestSocket(config);
            try
            {
                await socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("230730592460804", [])]);
                var connect = socket.ConnectAsync();
                var handshake = server.HandshakeAsync();
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
                await socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("150641817182376", [new FullJid { User = "150641817182376", Device = 0, Server = "lid" }])]);
                await socket.Inject(Peer, Party.Create());
                var sent = await socket.SendMessage(Peer, content);
                var stanza = server.WaitFor(n => n.tag == "message" && n.attrs["id"] == sent!.Key.Id, "the message stanza");
                var hex = Hex(Skeleton(stanza, "TESTID"));
                TestContext.Out.WriteLine(Dump(Skeleton(stanza, "TESTID")));
                return hex;
            }
            finally
            {
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static string Hex(BinaryNode node) => Convert.ToHexString(BufferWriter.EncodeBinaryNode(node).ToByteArray()).ToLowerInvariant();

        [Test]
        public async Task ListMessageStanza()
        {
            var hex = await SendAndCapture(new ListMessageContent { List = new ListOptions { Body = "b", ButtonText = "o", Sections = { new ListSection { Rows = { new("a", "A") } } } } });
            Assert.That(hex, Is.EqualTo(Golden["stanzas"]!["list"]!.GetValue<string>()));
        }

        [Test]
        public async Task NativeFlowButtonsStanza()
        {
            var hex = await SendAndCapture(new InteractiveMessageContent { Interactive = new InteractiveMessageOptions { Body = "b", NativeFlow = new NativeFlowOptions { Buttons = { NativeFlowButton.QuickReply("a", "A") } } } });
            Assert.That(hex, Is.EqualTo(Golden["stanzas"]!["nativeFlow"]!.GetValue<string>()));
        }
    }
}
