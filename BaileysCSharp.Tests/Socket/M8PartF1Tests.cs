using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Interactive;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Signal;
using Google.Protobuf;
using Proto;
using SkiaSharp;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M8 part F1: the interactive message builders (<c>interactive</c>, <c>replyButtons</c>, <c>template</c>, <c>list</c>, <c>nativeFlowResponse</c>,
    /// <c>buttonReply</c>), the native flow button helpers and grouping check, <c>getInteractiveResponse</c> and the full stanza including the
    /// <c>&lt;biz&gt;</c> node.
    /// Golden data (<c>TestData/interactive-golden.json</c>) was produced by running the upstream Baileys <c>Utils/interactive-messages.ts</c> unchanged in
    /// node 22 (<c>--experimental-strip-types</c>) with stubs for <c>protococktail</c> (enum numbers) and <c>@hapi/boom</c>; the
    /// <c>buttonReply</c> and view once entries mirror the corresponding lines of <c>generateWAMessageContent</c>. The expected protos are parsed from
    /// that JSON, so the comparison is field by field, including which fields are set.
    /// </summary>
    public class M8PartF1Tests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        private static readonly JsonNode Golden = JsonNode.Parse(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "interactive-golden.json")))!;

        private static Message Expected(string name) => JsonParser.Default.Parse<Message>(Golden["builders"]![name]!.ToJsonString());

        // ------------------------------------------------------------------ fake media

        private static readonly InteractiveMessageUtil.InteractiveMediaPreparer Prepare = media => Task.FromResult(media switch
        {
            BaileysCSharp.Core.Types.Sending.Media.ImageMessageContent => new Message { ImageMessage = new Message.Types.ImageMessage { Url = "https://m/img", Mimetype = "image/jpeg", DirectPath = "/img" } },
            BaileysCSharp.Core.Types.Sending.Media.VideoMessageContent => new Message { VideoMessage = new Message.Types.VideoMessage { Url = "https://m/vid", Mimetype = "video/mp4", DirectPath = "/vid" } },
            BaileysCSharp.Core.Types.Sending.Media.DocumentMessageContent doc => new Message { DocumentMessage = Doc(doc) },
            _ => throw new InvalidOperationException(),
        });

        private static Message.Types.DocumentMessage Doc(BaileysCSharp.Core.Types.Sending.Media.DocumentMessageContent doc)
        {
            var m = new Message.Types.DocumentMessage { Url = "https://m/doc", Mimetype = doc.Mimetype, DirectPath = "/doc" };
            if (doc.FileName != null) m.FileName = doc.FileName;
            return m;
        }

        private static Stream S() => new MemoryStream([1, 2, 3]);

        private static NativeFlowOptions Flow(params NativeFlowButton[] buttons) => new() { Buttons = buttons.ToList() };

        private static async Task<Message> Interactive(InteractiveMessageOptions options, RecordingLogger? logger = null)
            => new() { InteractiveMessage = await InteractiveMessageUtil.BuildInteractiveMessage(options, Prepare, logger) };

        private sealed class RecordingLogger : ILogger
        {
            public List<(object? Data, string Message)> Warnings { get; } = new();
            public LogLevel Level { get; set; }
            public void Warn(object? obj, string message) => Warnings.Add((obj, message));
            public void Warn(string message) => Warnings.Add((null, message));
            public void Debug(object? obj, string message) { }
            public void Debug(string message) { }
            public void Error(Exception ex, string message) { }
            public void Error(object? obj, string message) { }
            public void Error(string message) { }
            public void Info(object? obj, string message) { }
            public void Info(string message) { }
            public void Raw(object obj, string message) { }
            public void Trace(object? obj, string message) { }
            public void Trace(string message) { }
        }

        // ------------------------------------------------------------------ 1. golden protos

        private static IEnumerable<TestCaseData> GoldenCases()
        {
            var location = new Message.Types.LocationMessage { DegreesLatitude = -26.2, DegreesLongitude = 28.04, Name = "Jozi" };
            var quick = Flow(NativeFlowButton.QuickReply("a", "A"));

            var cases = new Dictionary<string, Func<Task<Message>>>
            {
                ["quickReplies"] = () => Interactive(new InteractiveMessageOptions
                {
                    Header = new InteractiveHeader { Title = "Head", Subtitle = "Sub" },
                    Body = "Pick a size",
                    Footer = "Shop",
                    NativeFlow = Flow(NativeFlowButton.QuickReply("size_s", "Small"), NativeFlowButton.QuickReply("size_l", "Large")),
                }),
                ["cta"] = () => Interactive(new InteractiveMessageOptions
                {
                    Body = "Links",
                    NativeFlow = Flow(
                        NativeFlowButton.CtaUrl("Open", "https://example.com/a?b=1&c=2"),
                        NativeFlowButton.CtaUrl("Open2", "https://example.com", "https://merchant.example.com"),
                        NativeFlowButton.CtaCall("Call", "+27123456789"),
                        NativeFlowButton.CtaCopy("Copy", "CODE-1")),
                }),
                ["singleSelect"] = () => Interactive(new InteractiveMessageOptions
                {
                    Body = "Choose",
                    NativeFlow = Flow(NativeFlowButton.SingleSelect("Menu",
                        new NativeFlowListSection { Title = "First", HighlightLabel = "Popular", Rows = { new NativeFlowListRow("r1", "Row 1", "d1", "h1"), new NativeFlowListRow("r2", "Row 2") } },
                        new NativeFlowListSection { Rows = { new NativeFlowListRow("r3", "Row 3") } })),
                }),
                ["sendLocation"] = () => Interactive(new InteractiveMessageOptions { Body = "Where", NativeFlow = Flow(NativeFlowButton.SendLocation("Share")) }),
                ["sendLocationNoText"] = () => Interactive(new InteractiveMessageOptions { NativeFlow = Flow(NativeFlowButton.SendLocation()) }),
                ["custom"] = () => Interactive(new InteractiveMessageOptions
                {
                    Body = "Custom",
                    NativeFlow = new NativeFlowOptions
                    {
                        MessageParamsJson = "{\"k\":1}",
                        MessageVersion = 2,
                        Buttons =
                        {
                            NativeFlowButton.Custom("galaxy_message", new Dictionary<string, object?>
                            {
                                ["flow_token"] = "t", ["n"] = 1, ["ok"] = true,
                                ["nested"] = new Dictionary<string, object?> { ["a"] = new object?[] { 1, "x", null } },
                            }),
                            NativeFlowButton.Custom("review_and_pay", "{\"x\":\"y\"}"),
                            NativeFlowButton.Custom("open_webview"),
                        },
                    },
                }),
                ["escaping"] = () => Interactive(new InteractiveMessageOptions
                {
                    Body = "Esc",
                    NativeFlow = Flow(NativeFlowButton.QuickReply("q\"1\\", "Hi <b>&'\u00e9\u4e2d\ud83d\ude00\n\t\u0001")),
                }),
                ["imageHeader"] = () => Interactive(new InteractiveMessageOptions { Header = new InteractiveHeader { Title = "T", Image = S() }, Body = "b", NativeFlow = quick }),
                ["videoHeader"] = () => Interactive(new InteractiveMessageOptions { Header = new InteractiveHeader { Video = S() }, NativeFlow = quick }),
                ["documentHeader"] = () => Interactive(new InteractiveMessageOptions { Header = new InteractiveHeader { Document = S(), Mimetype = "application/pdf", FileName = "a.pdf" }, NativeFlow = quick }),
                ["locationHeader"] = () => Interactive(new InteractiveMessageOptions { Header = new InteractiveHeader { Location = location }, NativeFlow = quick }),
                ["thumbnailHeader"] = () => Interactive(new InteractiveMessageOptions { Header = new InteractiveHeader { Title = "T", JpegThumbnail = [1, 2, 3] }, NativeFlow = quick }),
                ["carousel"] = () => Interactive(new InteractiveMessageOptions
                {
                    Body = "Cards",
                    Carousel = new InteractiveCarouselOptions
                    {
                        CardType = Message.Types.InteractiveMessage.Types.CarouselMessage.Types.CarouselCardType.HscrollCards,
                        Cards =
                        {
                            new InteractiveCarouselCard { Header = new InteractiveHeader { Title = "C1", Image = S() }, Body = "cb1", Footer = "cf1", Buttons = { NativeFlowButton.CtaUrl("Go", "https://x.y") } },
                            new InteractiveCarouselCard { Header = new InteractiveHeader { Video = S() }, Buttons = { NativeFlowButton.QuickReply("c2", "Two") } },
                        },
                    },
                }),

                ["replyButtons"] = async () => new Message { ButtonsMessage = await InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions { Body = "Continue?", Footer = "Foot", Buttons = { new("yes", "Yes"), new("no", "No") } }, Prepare) },
                ["replyButtonsRaw"] = async () => new Message
                {
                    ButtonsMessage = await InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions
                    {
                        Body = "Raw",
                        Buttons =
                        {
                            new Message.Types.ButtonsMessage.Types.Button { ButtonId = "x", ButtonText = new() { DisplayText = "X" } },
                            new Message.Types.ButtonsMessage.Types.Button { ButtonId = "y", ButtonText = new() { DisplayText = "Y" }, Type = Message.Types.ButtonsMessage.Types.Button.Types.Type.NativeFlow },
                        },
                    }, Prepare),
                },
                ["replyButtonsTitle"] = async () => new Message { ButtonsMessage = await InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions { Body = "Body", Header = new ButtonsHeader { Title = "Title" }, Buttons = { new("a", "A") } }, Prepare) },
                ["replyButtonsImage"] = async () => new Message { ButtonsMessage = await InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions { Body = "Caption", Header = new ButtonsHeader { Title = "ignored", Image = S() }, Buttons = { new("a", "A") } }, Prepare) },
                ["replyButtonsVideo"] = async () => new Message { ButtonsMessage = await InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions { Body = "V", Header = new ButtonsHeader { Video = S() }, Buttons = { new("a", "A") } }, Prepare) },
                ["replyButtonsDocument"] = async () => new Message { ButtonsMessage = await InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions { Body = "D", Header = new ButtonsHeader { Document = S(), Mimetype = "text/plain", FileName = "n.txt" }, Buttons = { new("a", "A") } }, Prepare) },
                ["replyButtonsLocation"] = async () => new Message { ButtonsMessage = await InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions { Body = "L", Header = new ButtonsHeader { Location = new Message.Types.LocationMessage { DegreesLatitude = 1, DegreesLongitude = 2 } }, Buttons = { new("a", "A") } }, Prepare) },

                ["template"] = async () => new Message
                {
                    TemplateMessage = await InteractiveMessageUtil.BuildTemplateMessage(new TemplateOptions
                    {
                        Body = "Hello", Footer = "Foot", TemplateId = "tpl1", Header = new ButtonsHeader { Title = "Head" },
                        Buttons =
                        {
                            TemplateMessageButton.QuickReply("q", "Q"), TemplateMessageButton.Url("U", "https://u.example"), TemplateMessageButton.Call("C", "+1555"),
                            new HydratedTemplateButton { Index = 9, QuickReplyButton = new() { DisplayText = "R", Id = "r" } },
                            new HydratedTemplateButton { CallButton = new() { DisplayText = "C2", PhoneNumber = "+2" } },
                        },
                    }, Prepare),
                },
                ["templateImage"] = async () => new Message { TemplateMessage = await InteractiveMessageUtil.BuildTemplateMessage(new TemplateOptions { Body = "Img", Header = new ButtonsHeader { Image = S() }, Buttons = { TemplateMessageButton.QuickReply("q", "Q") } }, Prepare) },
                ["templateDocument"] = async () => new Message { TemplateMessage = await InteractiveMessageUtil.BuildTemplateMessage(new TemplateOptions { Body = "Doc", Header = new ButtonsHeader { Document = S(), Mimetype = "application/pdf" }, Buttons = { TemplateMessageButton.QuickReply("q", "Q") } }, Prepare) },
                ["templateBare"] = async () => new Message { TemplateMessage = await InteractiveMessageUtil.BuildTemplateMessage(new TemplateOptions { Body = "Bare", Buttons = { TemplateMessageButton.Call("C", "1") } }, Prepare) },

                ["list"] = () => Task.FromResult(new Message
                {
                    ListMessage = InteractiveMessageUtil.BuildListMessage(new ListOptions
                    {
                        Title = "T", Body = "Pick", ButtonText = "Open", Footer = "F",
                        Sections =
                        {
                            new ListSection { Title = "S1", Rows = { new("a", "A", "da"), new("b", "B") } },
                            new ListSection { Rows = { new Message.Types.ListMessage.Types.Row { RowId = "c", Title = "C", Description = "dc" } } },
                        },
                    }),
                }),
                ["listMinimal"] = () => Task.FromResult(new Message { ListMessage = InteractiveMessageUtil.BuildListMessage(new ListOptions { Body = "Pick", ButtonText = "Open", Sections = { new ListSection { Rows = { new("a", "A") } } } }) }),

                ["nativeFlowResponse"] = () => Task.FromResult(new Message { InteractiveResponseMessage = InteractiveMessageUtil.BuildNativeFlowResponse(new NativeFlowResponseOptions { Name = "galaxy_message", Params = new Dictionary<string, object?> { ["flow_token"] = "tok", ["screen"] = 2 }, Body = "Sent" }) }),
                ["nativeFlowResponseJson"] = () => Task.FromResult(new Message { InteractiveResponseMessage = InteractiveMessageUtil.BuildNativeFlowResponse(new NativeFlowResponseOptions { Name = "cta_url", ParamsJson = "{\"raw\":true}", Version = 3 }) }),
                ["nativeFlowResponseDefaults"] = () => Task.FromResult(new Message { InteractiveResponseMessage = InteractiveMessageUtil.BuildNativeFlowResponse(new NativeFlowResponseOptions { Name = "x" }) }),
            };

            foreach (var (name, build) in cases)
            {
                yield return new TestCaseData(name, build).SetName("Golden_" + name);
            }
        }

        [TestCaseSource(nameof(GoldenCases))]
        public async Task Builders_ProduceTheProtoUpstreamProduces(string name, Func<Task<Message>> build)
        {
            var actual = await build();
            var expected = Expected(name);
            Assert.That(actual.ToString(), Is.EqualTo(expected.ToString()));
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(actual.ToByteArray(), Is.EqualTo(expected.ToByteArray()), "wire bytes");
        }

        // ------------------------------------------------------------------ 2. button helpers

        private static string ParamsOf(NativeFlowButton button) => InteractiveMessageUtil.BuildNativeFlowButton(button).ButtonParamsJson;

        [Test]
        public void ButtonHelpers_BuildTheExactButtonParamsJson()
        {
            Assert.That(ParamsOf(NativeFlowButton.QuickReply("id1", "Text")), Is.EqualTo("{\"display_text\":\"Text\",\"id\":\"id1\"}"));
            Assert.That(ParamsOf(NativeFlowButton.CtaUrl("Go", "https://a.b")), Is.EqualTo("{\"display_text\":\"Go\",\"url\":\"https://a.b\"}"));
            Assert.That(ParamsOf(NativeFlowButton.CtaUrl("Go", "https://a.b", "https://m.b")), Is.EqualTo("{\"display_text\":\"Go\",\"url\":\"https://a.b\",\"merchant_url\":\"https://m.b\"}"));
            Assert.That(ParamsOf(NativeFlowButton.CtaCall("Call", "+1")), Is.EqualTo("{\"display_text\":\"Call\",\"phone_number\":\"+1\"}"));
            Assert.That(ParamsOf(NativeFlowButton.CtaCopy("Copy", "X")), Is.EqualTo("{\"display_text\":\"Copy\",\"copy_code\":\"X\"}"));
            Assert.That(ParamsOf(NativeFlowButton.SendLocation("Share")), Is.EqualTo("{\"display_text\":\"Share\"}"));
            Assert.That(ParamsOf(NativeFlowButton.SendLocation()), Is.EqualTo("{}"));
            Assert.That(ParamsOf(NativeFlowButton.SendLocation("")), Is.EqualTo("{}"));
            Assert.That(ParamsOf(NativeFlowButton.Custom("x")), Is.EqualTo("{}"));
            Assert.That(ParamsOf(NativeFlowButton.Custom("x", new Dictionary<string, object?> { ["a"] = 1.5, ["b"] = null })), Is.EqualTo("{\"a\":1.5,\"b\":null}"));

            var select = NativeFlowButton.SingleSelect("Menu", new NativeFlowListSection { Title = "S", HighlightLabel = "Hot", Rows = { new("r", "R", "d", "h") } });
            Assert.That(ParamsOf(select), Is.EqualTo("{\"title\":\"Menu\",\"sections\":[{\"title\":\"S\",\"highlight_label\":\"Hot\",\"rows\":[{\"header\":\"h\",\"title\":\"R\",\"description\":\"d\",\"id\":\"r\"}]}]}"));
        }

        [TestCase("quick_reply")]
        [TestCase("cta_url")]
        [TestCase("cta_call")]
        [TestCase("cta_copy")]
        [TestCase("single_select")]
        [TestCase("send_location")]
        public void ButtonHelpers_UseTheFlowNameAsButtonName(string name)
        {
            NativeFlowButton button = name switch
            {
                "quick_reply" => NativeFlowButton.QuickReply("i", "t"),
                "cta_url" => NativeFlowButton.CtaUrl("t", "u"),
                "cta_call" => NativeFlowButton.CtaCall("t", "p"),
                "cta_copy" => NativeFlowButton.CtaCopy("t", "c"),
                "single_select" => NativeFlowButton.SingleSelect("t", new NativeFlowListSection { Rows = { new("a", "b") } }),
                _ => NativeFlowButton.SendLocation(),
            };
            Assert.That(InteractiveMessageUtil.BuildNativeFlowButton(button).Name, Is.EqualTo(name));
        }

        [Test]
        public void JsJson_MatchesJsonStringifyEscaping()
        {
            Assert.That(JsJson.Quote("a\"b\\c\n\r\t\b\f\u0001<>&'\u00e9\ud83d\ude00\u2028"), Is.EqualTo("\"a\\\"b\\\\c\\n\\r\\t\\b\\f\\u0001<>&'\u00e9\ud83d\ude00\u2028\""));
            Assert.That(JsJson.Quote("\ud800x"), Is.EqualTo("\"\\ud800x\""), "a lone surrogate is escaped");
            Assert.That(JsJson.Stringify(new Dictionary<string, object?> { ["n"] = 3.0, ["big"] = 12345678901L, ["f"] = 0.1, ["t"] = true }), Is.EqualTo("{\"n\":3,\"big\":12345678901,\"f\":0.1,\"t\":true}"));
            Assert.That(JsJson.Stringify(double.NaN), Is.EqualTo("null"));
        }

        // ------------------------------------------------------------------ 3. grouping validation and errors

        private static IEnumerable<string> WarningNames() => Golden["warnings"]!.AsObject().Select(p => p.Key).ToList();

        private static NativeFlowButton[] ButtonsFor(string name) => name switch
        {
            "ok10" => Enumerable.Range(0, 10).Select(i => (NativeFlowButton)NativeFlowButton.QuickReply("i" + i, "t")).ToArray(),
            "tooManyQuick" => Enumerable.Range(0, 11).Select(i => (NativeFlowButton)NativeFlowButton.QuickReply("i" + i, "t")).ToArray(),
            "ok3Cta" => Enumerable.Range(0, 3).Select(_ => (NativeFlowButton)NativeFlowButton.CtaUrl("t", "u")).ToArray(),
            "tooManyCta" => Enumerable.Range(0, 4).Select(_ => (NativeFlowButton)NativeFlowButton.CtaUrl("t", "u")).ToArray(),
            "mixedQuickFirst" => [NativeFlowButton.QuickReply("a", "a"), NativeFlowButton.CtaUrl("t", "u")],
            "mixedCtaFirst" => [NativeFlowButton.CtaUrl("t", "u"), NativeFlowButton.QuickReply("a", "a")],
            "custom4" => Enumerable.Range(0, 4).Select(_ => (NativeFlowButton)NativeFlowButton.Custom("galaxy_message")).ToArray(),
            "empty" => [],
            _ => throw new ArgumentException(name),
        };

        [TestCaseSource(nameof(WarningNames))]
        public async Task Grouping_WarnsExactlyWhenUpstreamDoes_AndNeverThrows(string name)
        {
            var logger = new RecordingLogger();
            await Interactive(new InteractiveMessageOptions { NativeFlow = Flow(ButtonsFor(name)) }, logger);

            var expected = Golden["warnings"]![name]!.AsArray();
            Assert.That(logger.Warnings, Has.Count.EqualTo(expected.Count));
            if (expected.Count == 1)
            {
                var data = JsonSerializer.SerializeToNode(logger.Warnings[0].Data)!;
                Assert.That(logger.Warnings[0].Message, Is.EqualTo(expected[0]!["message"]!.GetValue<string>()));
                Assert.That(data["count"]!.GetValue<int>(), Is.EqualTo(expected[0]!["count"]!.GetValue<int>()));
                Assert.That(data["max"]!.GetValue<int>(), Is.EqualTo(expected[0]!["max"]!.GetValue<int>()));
                Assert.That(data["mixed"]!.GetValue<bool>(), Is.EqualTo(expected[0]!["mixed"]!.GetValue<bool>()));
            }

            Assert.That(InteractiveMessageUtil.CheckNativeFlowButtonGrouping(ButtonsFor(name).Select(InteractiveMessageUtil.BuildNativeFlowButton).ToList()), Is.EqualTo(expected.Count == 1));
        }

        private static IEnumerable<string> ErrorNames() => Golden["errors"]!.AsObject().Select(p => p.Key).ToList();

        private static Task Throwing(string name) => name switch
        {
            "neither" => InteractiveMessageUtil.BuildInteractiveMessage(new InteractiveMessageOptions { Body = "x" }, Prepare),
            "both" => InteractiveMessageUtil.BuildInteractiveMessage(new InteractiveMessageOptions { NativeFlow = Flow(), Carousel = new InteractiveCarouselOptions() }, Prepare),
            "twoMedia" => InteractiveMessageUtil.BuildInteractiveMessage(new InteractiveMessageOptions { Header = new InteractiveHeader { Image = S(), Video = S() }, NativeFlow = Flow() }, Prepare),
            "docNoMime" => InteractiveMessageUtil.BuildInteractiveMessage(new InteractiveMessageOptions { Header = new InteractiveHeader { Document = S() }, NativeFlow = Flow() }, Prepare),
            "emptyCarousel" => InteractiveMessageUtil.BuildInteractiveMessage(new InteractiveMessageOptions { Carousel = new InteractiveCarouselOptions() }, Prepare),
            "cardNoMedia" => InteractiveMessageUtil.BuildInteractiveMessage(new InteractiveMessageOptions { Carousel = new InteractiveCarouselOptions { Cards = { new InteractiveCarouselCard { Header = new InteractiveHeader { Title = "x" } } } } }, Prepare),
            "singleSelectEmpty" => Task.Run(() => InteractiveMessageUtil.BuildNativeFlowButton(NativeFlowButton.SingleSelect("t", new NativeFlowListSection()))),
            "replyEmpty" => InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions { Body = "x" }, Prepare),
            "replyTwoMedia" => InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions { Body = "x", Header = new ButtonsHeader { Image = S(), Location = new Message.Types.LocationMessage() }, Buttons = { new("a", "a") } }, Prepare),
            "replyDocNoMime" => InteractiveMessageUtil.BuildButtonsMessage(new ReplyButtonsOptions { Body = "x", Header = new ButtonsHeader { Document = S() }, Buttons = { new("a", "a") } }, Prepare),
            "templateEmpty" => InteractiveMessageUtil.BuildTemplateMessage(new TemplateOptions { Body = "x" }, Prepare),
            "listNoRows" => Task.Run(() => InteractiveMessageUtil.BuildListMessage(new ListOptions { Body = "x", ButtonText = "y", Sections = { new ListSection() } })),
            _ => throw new ArgumentException(name),
        };

        [TestCaseSource(nameof(ErrorNames))]
        public void Validation_ThrowsTheSameBoomAsUpstream(string name)
        {
            var expected = Golden["errors"]![name]!;
            var ex = Assert.ThrowsAsync<Boom>(() => Throwing(name));
            Assert.That(ex!.Message, Is.EqualTo(expected["message"]!.GetValue<string>()));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(expected["status"]!.GetValue<int>()));
        }

        // ------------------------------------------------------------------ 4. getInteractiveResponse

        private static IEnumerable<string> ResponseNames() => Golden["responses"]!.AsObject().Where(p => p.Key != "nullInput").Select(p => p.Key).ToList();

        private static JsonNode? Describe(InteractiveResponse? response)
        {
            if (response == null) return null;
            var o = new JsonObject();
            switch (response)
            {
                case ButtonsInteractiveResponse b:
                    o["type"] = "buttons"; o["id"] = b.Id; o["text"] = b.Text; break;
                case TemplateInteractiveResponse t:
                    o["type"] = "template"; o["id"] = t.Id; o["text"] = t.Text; o["index"] = t.Index;
                    if (t.CarouselCardIndex != null) o["carouselCardIndex"] = t.CarouselCardIndex; break;
                case ListInteractiveResponse l:
                    o["type"] = "list"; o["id"] = l.Id; o["title"] = l.Title;
                    if (l.Description != null) o["description"] = l.Description; break;
                case NativeFlowInteractiveResponse n:
                    o["type"] = "native_flow"; o["name"] = n.Name;
                    if (n.Version != null) o["version"] = n.Version;
                    if (n.ParamsJson != null) o["paramsJson"] = n.ParamsJson;
                    if (n.Params != null) o["params"] = JsonNode.Parse(n.Params.Value.GetRawText());
                    if (n.Id != null) o["id"] = n.Id;
                    o["text"] = n.Text; break;
            }

            if (response.QuotedId != null) o["quotedId"] = response.QuotedId;
            if (response.QuotedParticipant != null) o["quotedParticipant"] = response.QuotedParticipant;
            return o;
        }

        private static string Canon(JsonNode? node) => node == null ? "undefined" : JsonSerializer.Serialize(Sort(node));

        private static JsonNode? Sort(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    var sorted = new JsonObject();
                    foreach (var p in obj.OrderBy(p => p.Key, StringComparer.Ordinal)) sorted[p.Key] = Sort(p.Value?.DeepClone());
                    return sorted;
                case JsonArray arr:
                    var copy = new JsonArray();
                    foreach (var item in arr) copy.Add(Sort(item?.DeepClone()));
                    return copy;
                default:
                    return node?.DeepClone();
            }
        }

        [TestCaseSource(nameof(ResponseNames))]
        public void GetInteractiveResponse_ParsesLikeUpstream(string name)
        {
            var entry = Golden["responses"]![name]!;
            var content = JsonParser.Default.Parse<Message>(entry["content"]!.ToJsonString());

            Assert.That(Canon(Describe(InteractiveMessageUtil.GetInteractiveResponse(content))), Is.EqualTo(Canon(entry["asContent"])));
            var web = new WebMessageInfo { Key = new MessageKey { Id = "K" }, Message = content };
            Assert.That(Canon(Describe(InteractiveMessageUtil.GetInteractiveResponse(web))), Is.EqualTo(Canon(entry["asWebMessageInfo"])));
        }

        [Test]
        public void GetInteractiveResponse_NullInputsGiveNull()
        {
            Assert.That(InteractiveMessageUtil.GetInteractiveResponse((Message?)null), Is.Null);
            Assert.That(InteractiveMessageUtil.GetInteractiveResponse((WebMessageInfo?)null), Is.Null);
            Assert.That(InteractiveMessageUtil.GetInteractiveResponse(new WebMessageInfo()), Is.Null);
        }

        [Test]
        public void GetInteractiveResponse_ExposesTypedFields()
        {
            var json = JsonParser.Default.Parse<Message>(Golden["responses"]!["nativeSingleSelect"]!["content"]!.ToJsonString());
            var response = (NativeFlowInteractiveResponse)InteractiveMessageUtil.GetInteractiveResponse(json)!;
            Assert.That(response.Id, Is.EqualTo("row1"));
            Assert.That(response.Name, Is.EqualTo("single_select"));
            Assert.That(response.Version, Is.EqualTo(3));
            Assert.That(response.Text, Is.EqualTo("Row 1"));
            Assert.That(response.Params!.Value.GetProperty("title").GetString(), Is.EqualTo("Row 1"));
            Assert.That(response.QuotedId, Is.EqualTo("ABC"));
            Assert.That(response.QuotedParticipant, Is.EqualTo("1@s.whatsapp.net"));

            var carousel = (TemplateInteractiveResponse)InteractiveMessageUtil.GetInteractiveResponse(
                JsonParser.Default.Parse<Message>(Golden["responses"]!["templateCarousel"]!["content"]!.ToJsonString()))!;
            Assert.That(carousel.CarouselCardIndex, Is.EqualTo(0u), "card 0 is kept");
        }

        // ------------------------------------------------------------------ 5. generateWAMessageContent

        private sealed class TestOptions : BaileysCSharp.Core.Types.Sending.Interfaces.IMessageContentGenerationOptions
        {
            public ILogger Logger { get; set; } = null!;
            public string? MediaTypeOveride { get; set; }
            public Func<Stream, MediaUploadOptions, Task<MediaUploadResult>> Upload { get; set; } = null!;
            public Func<string, Task<WAUrlInfo?>>? GetUrlInfo { get; set; }
            public ulong? MediaUploadTimeoutMs { get; set; }
            public string? BackgroundColor { get; set; }
            public ulong? Font { get; set; }
        }

        private static TestOptions Options(Func<Stream, MediaUploadOptions, Task<MediaUploadResult>>? upload = null)
            => new() { Logger = Quiet, Upload = upload ?? ((_, _) => Task.FromResult(new MediaUploadResult { Url = "https://u", DirectPath = "/p" })) };

        private static InteractiveMessageContent Quick(bool viewOnce = false) => new()
        {
            ViewOnce = viewOnce,
            Interactive = new InteractiveMessageOptions
            {
                Header = new InteractiveHeader { Title = "Head", Subtitle = "Sub" },
                Body = "Pick a size",
                Footer = "Shop",
                NativeFlow = Flow(NativeFlowButton.QuickReply("size_s", "Small"), NativeFlowButton.QuickReply("size_l", "Large")),
            },
        };

        /// <summary>The random 32 byte message secret is added to every message but reactions and poll updates; drops it for the comparison.</summary>
        private static void StripSecret(Message m)
        {
            Assert.That(m.MessageContextInfo?.MessageSecret.Length, Is.EqualTo(32));
            m.MessageContextInfo = null;
        }

        [Test]
        public async Task Generate_Interactive_IsTheBuilderOutput_WithAMessageSecret()
        {
            var m = await MessageUtil.GenerateWAMessageContent(Quick(), Options());
            StripSecret(m);
            Assert.That(m, Is.EqualTo(Expected("quickReplies")));
        }

        [Test]
        public async Task Generate_ViewOnce_WrapsLikeUpstream_AndNothingElse()
        {
            var wrapped = await MessageUtil.GenerateWAMessageContent(Quick(viewOnce: true), Options());
            StripSecret(wrapped);
            Assert.That(wrapped, Is.EqualTo(Expected("viewOnceInteractive")));

            var buttons = await MessageUtil.GenerateWAMessageContent(new ReplyButtonsMessageContent
            {
                ViewOnce = true,
                ReplyButtons = new ReplyButtonsOptions { Body = "Continue?", Footer = "Foot", Buttons = { new("yes", "Yes"), new("no", "No") } },
            }, Options());
            StripSecret(buttons);
            Assert.That(buttons, Is.EqualTo(Expected("viewOnceButtons")));

            var plain = await MessageUtil.GenerateWAMessageContent(Quick(), Options());
            Assert.That(plain.ViewOnceMessage, Is.Null, "no wrapper without viewOnce");
            Assert.That(plain.DocumentWithCaptionMessage, Is.Null);
            Assert.That(plain.InteractiveMessage, Is.Not.Null);
        }

        [Test]
        public async Task Generate_ButtonReply_MatchesUpstream()
        {
            var template = await MessageUtil.GenerateWAMessageContent(new ButtonReplyMessageContent { Type = ButtonReplyType.Template, ButtonReply = new ButtonReplyInfo { DisplayText = "Go", Id = "q1", Index = 2 } }, Options());
            StripSecret(template);
            Assert.That(template, Is.EqualTo(Expected("buttonReplyTemplate")));

            var carousel = await MessageUtil.GenerateWAMessageContent(new ButtonReplyMessageContent { Type = ButtonReplyType.Template, ButtonReply = new ButtonReplyInfo { DisplayText = "Go", Id = "q1", Index = 0, CarouselCardIndex = 0 } }, Options());
            StripSecret(carousel);
            Assert.That(carousel, Is.EqualTo(Expected("buttonReplyTemplateCarousel")));
            Assert.That(carousel.TemplateButtonReplyMessage.HasSelectedCarouselCardIndex, Is.True, "card index 0 is set, not dropped");

            var plain = await MessageUtil.GenerateWAMessageContent(new ButtonReplyMessageContent { Type = ButtonReplyType.Plain, ButtonReply = new ButtonReplyInfo { DisplayText = "Yes", Id = "yes" } }, Options());
            StripSecret(plain);
            Assert.That(plain, Is.EqualTo(Expected("buttonReplyPlain")));
        }

        [Test]
        public async Task Generate_Mentions_AndContextInfoMerge_ForEveryContentType()
        {
            var mention = new[] { "1@s.whatsapp.net" };
            var context = () => new ContextInfo { StanzaId = "Q", IsForwarded = true };
            var contents = new IAnyMessageContent[]
            {
                new InteractiveMessageContent { Interactive = new InteractiveMessageOptions { Body = "b", NativeFlow = Flow(NativeFlowButton.QuickReply("a", "A")) }, Mentions = mention, ContextInfo = context() },
                new ReplyButtonsMessageContent { ReplyButtons = new ReplyButtonsOptions { Body = "b", Buttons = { new("a", "A") } }, Mentions = mention, ContextInfo = context() },
                new TemplateMessageContent { Template = new TemplateOptions { Body = "b", Buttons = { TemplateMessageButton.Call("c", "1") } }, Mentions = mention, ContextInfo = context() },
                new ListMessageContent { List = new ListOptions { Body = "b", ButtonText = "o", Sections = { new ListSection { Rows = { new("a", "A") } } } }, Mentions = mention, ContextInfo = context() },
            };
            foreach (var content in contents)
            {
                var m = await MessageUtil.GenerateWAMessageContent(content, Options());
                var ci = ((IContextable?)m.InteractiveMessage ?? (IContextable?)m.ButtonsMessage ?? (IContextable?)m.TemplateMessage ?? m.ListMessage)!.ContextInfo;
                Assert.That(ci.MentionedJid, Is.EqualTo(mention), content.GetType().Name);
                Assert.That(ci.StanzaId, Is.EqualTo("Q"), content.GetType().Name);
                Assert.That(ci.IsForwarded, Is.True, content.GetType().Name);
            }

            var response = await MessageUtil.GenerateWAMessageContent(new NativeFlowResponseMessageContent
            {
                NativeFlowResponse = new NativeFlowResponseOptions { Name = "x" },
                ContextInfo = new ContextInfo { StanzaId = "R" },
            }, Options());
            Assert.That(response.InteractiveResponseMessage.ContextInfo.StanzaId, Is.EqualTo("R"));
            StripSecret(response);
            response.InteractiveResponseMessage.ContextInfo = null;
            Assert.That(response, Is.EqualTo(Expected("nativeFlowResponseDefaults")));
        }

        [Test]
        public async Task Generate_ImageHeader_UploadsThroughTheNormalMediaPath()
        {
            using var bitmap = new SKBitmap(8, 8);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            var uploads = 0;
            var m = await MessageUtil.GenerateWAMessageContent(new InteractiveMessageContent
            {
                Interactive = new InteractiveMessageOptions
                {
                    Header = new InteractiveHeader { Title = "T", Image = new MemoryStream(data.ToArray()) },
                    Body = "b",
                    NativeFlow = Flow(NativeFlowButton.QuickReply("a", "A")),
                },
            }, Options((stream, opts) =>
            {
                uploads++;
                Assert.That(opts.MediaType, Is.EqualTo("Image"));
                return Task.FromResult(new MediaUploadResult { Url = "https://mmg.whatsapp.net/x", DirectPath = "/v/x" });
            }));

            var header = m.InteractiveMessage.Header;
            Assert.That(uploads, Is.EqualTo(1));
            Assert.That(header.HasMediaAttachment, Is.True);
            Assert.That(header.Title, Is.EqualTo("T"));
            Assert.That(header.ImageMessage.DirectPath, Is.EqualTo("/v/x"));
            Assert.That(header.ImageMessage.MediaKey.Length, Is.EqualTo(32));
            Assert.That(header.ImageMessage.Width, Is.EqualTo(8u));
        }

        [Test]
        public async Task Generate_DocumentHeader_KeepsMimetypeAndFileName()
        {
            var m = await MessageUtil.GenerateWAMessageContent(new ReplyButtonsMessageContent
            {
                ReplyButtons = new ReplyButtonsOptions { Body = "doc", Header = new ButtonsHeader { Document = new MemoryStream([1, 2, 3]), Mimetype = "application/pdf", FileName = "a.pdf" }, Buttons = { new("a", "A") } },
            }, Options());
            Assert.That(m.ButtonsMessage.HeaderType, Is.EqualTo(Message.Types.ButtonsMessage.Types.HeaderType.Document));
            Assert.That(m.ButtonsMessage.DocumentMessage.FileName, Is.EqualTo("a.pdf"));
            Assert.That(m.ButtonsMessage.DocumentMessage.Mimetype, Is.EqualTo("application/pdf"));
            Assert.That(m.ButtonsMessage.DocumentMessage.FileLength, Is.EqualTo(3ul));
        }

        [Test]
        public async Task Quoted_ContextInfo_LandsOnTheInnerMessage_ThroughAViewOnceWrapper()
        {
            var content = await MessageUtil.GenerateWAMessageContent(Quick(viewOnce: true), Options());
            var quoted = new WebMessageInfo { Key = new MessageKey { Id = "QID", RemoteJid = "1@s.whatsapp.net", FromMe = false }, Message = new Message { Conversation = "hi" } };
            var info = MessageUtil.GenerateWAMessageFromContent("1@s.whatsapp.net", content, new MessageGenerationOptions(null!) { Quoted = quoted, UserJid = "2@s.whatsapp.net" });
            Assert.That(info.Message.ViewOnceMessage.Message.InteractiveMessage.ContextInfo.StanzaId, Is.EqualTo("QID"));
        }

        // ------------------------------------------------------------------ 6. the stanza

        private const string MePn = "27000000001:3@s.whatsapp.net";
        private const string MeLid = "9000000001:3@lid";
        private const string PeerLid = "150641817182376@lid";
        private const string Group = "120363000000000001@g.us";

        private sealed class TestSocket : WASocket
        {
            public TestSocket(SocketConfig config) : base(config) { }
            public Task Inject(string jid, Party party) => Repository.InjectE2ESessionAsync(jid, party.Bundle());
        }

        private sealed class Rig : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public FakeWaServer Server { get; }
            public InMemorySignalKeyStore Keys { get; } = new();
            public TestSocket Socket { get; }
            private readonly SocketConfig config;

            public Rig()
            {
                Server = new FakeWaServer(Transport);
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                creds.Account = new BaileysCSharp.Core.Auth.Account { Details = [1], AccountSignature = [2], AccountSignatureKey = [3], DeviceSignature = [4] };
                var group = new GroupMetadataModel { ID = Group, AddressingMode = "lid", Participants = [new GroupParticipantModel { ID = PeerLid }] };
                config = new SocketConfig
                {
                    SessionName = "m8f1-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = Keys },
                    Logger = Quiet,
                    TransportFactory = () => Transport,
                    NoiseCertificateRoot = Server.Root,
                    CachedGroupMetadata = (jid, _) => Task.FromResult<GroupMetadataModel?>(jid == Group ? group : null),
                };
                Socket = new TestSocket(config);
                // my own account has no other devices: a group send looks my account up too
                Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("9000000001", [])]).GetAwaiter().GetResult();
            }

            public async Task ConnectAsync()
            {
                var connect = Socket.ConnectAsync();
                var handshake = Server.HandshakeAsync();
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
                await Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("150641817182376", [new FullJid { User = "150641817182376", Device = 0, Server = "lid" }])]);
                await Socket.Inject("150641817182376@lid", Party.Create());
            }

            public void Dispose()
            {
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static BinaryNode[] Children(BinaryNode node) => node.content as BinaryNode[] ?? [];

        private static string Describe(BinaryNode? biz)
        {
            if (biz == null) return "none";
            var child = Children(biz).Single();
            var inner = Children(child).FirstOrDefault();
            static string Attrs(BinaryNode n) => string.Join(",", n.attrs.Select(a => a.Key + "=" + a.Value));
            return $"{biz.tag}>{child.tag}[{Attrs(child)}]" + (inner == null ? "" : $">{inner.tag}[{Attrs(inner)}]");
        }

        private static IEnumerable<TestCaseData> StanzaCases()
        {
            yield return new TestCaseData((Func<IAnyMessageContent>)(() => Quick()), "biz>interactive[type=native_flow,v=1]>native_flow[name=quick_reply]").SetName("Stanza_QuickReplies");
            yield return new TestCaseData((Func<IAnyMessageContent>)(() => new InteractiveMessageContent { Interactive = new InteractiveMessageOptions { Body = "b", NativeFlow = Flow(NativeFlowButton.CtaUrl("t", "https://u")) } }),
                "biz>interactive[type=native_flow,v=1]>native_flow[name=cta_url]").SetName("Stanza_CtaUrl");
            yield return new TestCaseData((Func<IAnyMessageContent>)(() => new InteractiveMessageContent { Interactive = new InteractiveMessageOptions { Body = "b", NativeFlow = Flow(NativeFlowButton.SingleSelect("m", new NativeFlowListSection { Rows = { new("a", "A") } })) } }),
                "biz>interactive[type=native_flow,v=1]>native_flow[name=mixed]").SetName("Stanza_SingleSelectIsMixed");
            yield return new TestCaseData((Func<IAnyMessageContent>)(() => Quick(viewOnce: true)), "biz>interactive[type=native_flow,v=1]>native_flow[name=quick_reply]").SetName("Stanza_ViewOnceInteractive");
            yield return new TestCaseData((Func<IAnyMessageContent>)(() => new ReplyButtonsMessageContent { ReplyButtons = new ReplyButtonsOptions { Body = "b", Buttons = { new("a", "A") } } }), "biz>buttons[]").SetName("Stanza_ReplyButtons");
            yield return new TestCaseData((Func<IAnyMessageContent>)(() => new ListMessageContent { List = new ListOptions { Body = "b", ButtonText = "o", Sections = { new ListSection { Rows = { new("a", "A") } } } } }), "biz>list[type=single_select,v=2]").SetName("Stanza_List");
            yield return new TestCaseData((Func<IAnyMessageContent>)(() => new TemplateMessageContent { Template = new TemplateOptions { Body = "b", Buttons = { TemplateMessageButton.Call("c", "1") } } }), "none").SetName("Stanza_TemplateHasNoBiz");
            yield return new TestCaseData((Func<IAnyMessageContent>)(() => new NativeFlowResponseMessageContent { NativeFlowResponse = new NativeFlowResponseOptions { Name = "x" } }), "none").SetName("Stanza_NativeFlowResponseHasNoBiz");
            yield return new TestCaseData((Func<IAnyMessageContent>)(() => new TextMessageContent { Text = "hi", DisableLinkPreview = true }), "none").SetName("Stanza_TextHasNoBiz");
        }

        [TestCaseSource(nameof(StanzaCases))]
        public async Task SendMessage_Stanza_CarriesTheBizNodeUpstreamWouldAdd(Func<IAnyMessageContent> content, string expected)
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendMessage(Group, content());
            Assert.That(sent, Is.Not.Null);
            var stanza = rig.Server.WaitFor(n => n.tag == "message" && n.attrs["id"] == sent!.Key.Id, "the message stanza");

            Assert.That(Describe(Children(stanza).FirstOrDefault(c => c.tag == "biz")), Is.EqualTo(expected));
            Assert.That(Children(stanza).Any(c => c.tag == "participants"), Is.True, "still an encrypted group stanza");
        }

        [Test]
        public async Task SendMessage_ReturnsTheGeneratedInteractiveMessage()
        {
            using var rig = new Rig();
            await rig.ConnectAsync();
            var sent = await rig.Socket.SendMessage(Group, Quick());
            Assert.That(sent!.Message.InteractiveMessage.NativeFlowMessage.Buttons[0].Name, Is.EqualTo("quick_reply"));
            Assert.That(sent.Message.InteractiveMessage.NativeFlowMessage.MessageVersion, Is.EqualTo(1));
        }
    }
}
