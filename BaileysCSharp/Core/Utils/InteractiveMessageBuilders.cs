using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Sending.Interactive;
using BaileysCSharp.Core.Types.Sending.Media;
using Google.Protobuf;
using Proto;
using System.Text.Json;
using NativeFlowButtonProto = Proto.Message.Types.InteractiveMessage.Types.NativeFlowMessage.Types.NativeFlowButton;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Message builders of Baileys <c>Utils/interactive-messages.ts</c>: buttons, lists, templates, interactive messages (native flow, carousel)
    /// and native flow responses, plus <see cref="GetInteractiveResponse(WebMessageInfo?)"/> to read the replies.
    /// </summary>
    public static partial class InteractiveMessageUtil
    {
        public const int MaxQuickReplyButtons = 10;
        public const int MaxCtaButtons = 3;

        /// <summary>Uploads one media item and returns the message content holding it (Baileys <c>InteractiveMediaPreparer</c>).</summary>
        public delegate Task<Message> InteractiveMediaPreparer(AnyMediaMessageContent media);

        private static Boom Bad(string message) => new(message, new BoomData(400));

        /// <summary>Builds the proto of one native flow button (Baileys <c>buildNativeFlowButton</c>).</summary>
        public static NativeFlowButtonProto BuildNativeFlowButton(NativeFlowButton button)
        {
            switch (button)
            {
                case CustomNativeFlowButton custom:
                    return new NativeFlowButtonProto
                    {
                        Name = custom.Name,
                        ButtonParamsJson = custom.ButtonParamsJson ?? JsJson.Stringify(custom.Params ?? new Dictionary<string, object?>()),
                    };
                case QuickReplyButton quick:
                    return Flow("quick_reply", JsJson.Object(("display_text", Opt(quick.Text)), ("id", Opt(quick.Id))));
                case CtaUrlButton url:
                    return Flow("cta_url", JsJson.Object(
                        ("display_text", Opt(url.Text)),
                        ("url", Opt(url.Url)),
                        ("merchant_url", string.IsNullOrEmpty(url.MerchantUrl) ? JsJson.Omit : url.MerchantUrl)));
                case CtaCallButton call:
                    return Flow("cta_call", JsJson.Object(("display_text", Opt(call.Text)), ("phone_number", Opt(call.PhoneNumber))));
                case CtaCopyButton copy:
                    return Flow("cta_copy", JsJson.Object(("display_text", Opt(copy.Text)), ("copy_code", Opt(copy.Code))));
                case SingleSelectButton select:
                    if (!select.Sections.Any(s => s.Rows.Count > 0))
                    {
                        throw Bad("single_select needs at least one row");
                    }

                    return Flow("single_select", JsJson.Object(
                        ("title", Opt(select.Title)),
                        ("sections", select.Sections.Select(section => (object?)new Dictionary<string, object?>
                        {
                            ["title"] = Opt(section.Title),
                            // keys are written in insertion order of the dictionary
                            ["highlight_label"] = string.IsNullOrEmpty(section.HighlightLabel) ? JsJson.Omit : section.HighlightLabel,
                            ["rows"] = section.Rows.Select(row => (object?)new Dictionary<string, object?>
                            {
                                ["header"] = row.Header ?? "",
                                ["title"] = Opt(row.Title),
                                ["description"] = row.Description ?? "",
                                ["id"] = Opt(row.Id),
                            }).ToList(),
                        }).ToList())));
                case SendLocationButton location:
                    return Flow("send_location", string.IsNullOrEmpty(location.Text) ? "{}" : JsJson.Object(("display_text", location.Text)));
                default:
                    throw Bad("Unknown native flow button " + button?.GetType().Name);
            }
        }

        private static object Opt(string? value) => value ?? JsJson.Omit;

        private static NativeFlowButtonProto Flow(string name, string paramsJson) => new() { Name = name, ButtonParamsJson = paramsJson };

        /// <summary>
        /// Whether buttons break the grouping WhatsApp requires: quick replies only (up to 10) or call-to-action buttons only (up to 3). WA Web does not
        /// render a message that breaks it. Like Baileys it only logs a warning when <paramref name="logger"/> is given; it never throws.
        /// </summary>
        public static bool CheckNativeFlowButtonGrouping(IReadOnlyList<NativeFlowButtonProto> buttons, ILogger? logger = null)
        {
            if (buttons.Count == 0)
            {
                return false;
            }

            var firstIsQuickReply = buttons[0].Name == "quick_reply";
            var max = firstIsQuickReply ? MaxQuickReplyButtons : MaxCtaButtons;
            var mixed = buttons.Any(b => (b.Name == "quick_reply") != firstIsQuickReply);
            var violates = mixed || buttons.Count > max;
            if (violates)
            {
                logger?.Warn(new { count = buttons.Count, max, mixed }, "native flow buttons break WhatsApp grouping rules; recipients may not see this message");
            }

            return violates;
        }

        private static async Task<Message.Types.InteractiveMessage.Types.Header> BuildInteractiveHeader(InteractiveHeader header, InteractiveMediaPreparer prepareMedia)
        {
            var media = new object?[] { header.Image, header.Video, header.Document, header.Location }.Count(m => m != null);
            if (media > 1)
            {
                throw Bad("An interactive header can carry only one of image, video, document or location");
            }

            var result = new Message.Types.InteractiveMessage.Types.Header { HasMediaAttachment = media == 1 };
            if (header.Title != null) result.Title = header.Title;
            if (header.Subtitle != null) result.Subtitle = header.Subtitle;

            if (header.Image != null)
            {
                result.ImageMessage = (await prepareMedia(new ImageMessageContent { Image = header.Image }).ConfigureAwait(false)).ImageMessage;
            }
            else if (header.Video != null)
            {
                result.VideoMessage = (await prepareMedia(new VideoMessageContent { Video = header.Video }).ConfigureAwait(false)).VideoMessage;
            }
            else if (header.Document != null)
            {
                if (string.IsNullOrEmpty(header.Mimetype))
                {
                    throw Bad("A document header needs a mimetype");
                }

                result.DocumentMessage = (await prepareMedia(new DocumentMessageContent { Document = header.Document, Mimetype = header.Mimetype, FileName = header.FileName! }).ConfigureAwait(false)).DocumentMessage;
            }
            else if (header.Location != null)
            {
                result.LocationMessage = header.Location;
            }
            else if (header.JpegThumbnail != null)
            {
                result.JpegThumbnail = ByteString.CopyFrom(header.JpegThumbnail);
            }

            return result;
        }

        /// <summary>Builds an <c>interactiveMessage</c> the way WA Web expects to render it (Baileys <c>buildInteractiveMessage</c>).</summary>
        public static async Task<Message.Types.InteractiveMessage> BuildInteractiveMessage(InteractiveMessageOptions options, InteractiveMediaPreparer prepareMedia, ILogger? logger = null)
        {
            if ((options.NativeFlow != null) == (options.Carousel != null))
            {
                throw Bad("Set exactly one of interactive.nativeFlow or interactive.carousel");
            }

            var message = new Message.Types.InteractiveMessage();
            if (options.Header != null)
            {
                message.Header = await BuildInteractiveHeader(options.Header, prepareMedia).ConfigureAwait(false);
            }

            if (options.Body != null)
            {
                message.Body = new Message.Types.InteractiveMessage.Types.Body { Text = options.Body };
            }

            if (options.Footer != null)
            {
                message.Footer = new Message.Types.InteractiveMessage.Types.Footer { Text = options.Footer };
            }

            if (options.NativeFlow != null)
            {
                var buttons = options.NativeFlow.Buttons.Select(BuildNativeFlowButton).ToList();
                CheckNativeFlowButtonGrouping(buttons, logger);
                var flow = new Message.Types.InteractiveMessage.Types.NativeFlowMessage();
                flow.Buttons.AddRange(buttons);
                if (options.NativeFlow.MessageParamsJson != null) flow.MessageParamsJson = options.NativeFlow.MessageParamsJson;
                // WA Web shows a placeholder unless messageVersion is set and <= 1
                flow.MessageVersion = options.NativeFlow.MessageVersion ?? 1;
                message.NativeFlowMessage = flow;
            }
            else
            {
                var carousel = options.Carousel!;
                if (carousel.Cards.Count == 0)
                {
                    throw Bad("A carousel needs at least one card");
                }

                var cards = await Task.WhenAll(carousel.Cards.Select(async card =>
                {
                    var header = await BuildInteractiveHeader(card.Header, prepareMedia).ConfigureAwait(false);
                    if (header.ImageMessage == null && header.VideoMessage == null)
                    {
                        throw Bad("Each carousel card needs an image or video header");
                    }

                    var buttons = card.Buttons.Select(BuildNativeFlowButton).ToList();
                    CheckNativeFlowButtonGrouping(buttons, logger);
                    var flow = new Message.Types.InteractiveMessage.Types.NativeFlowMessage { MessageVersion = 1 };
                    flow.Buttons.AddRange(buttons);
                    var cardMessage = new Message.Types.InteractiveMessage { Header = header, NativeFlowMessage = flow };
                    if (card.Body != null) cardMessage.Body = new Message.Types.InteractiveMessage.Types.Body { Text = card.Body };
                    if (card.Footer != null) cardMessage.Footer = new Message.Types.InteractiveMessage.Types.Footer { Text = card.Footer };
                    return cardMessage;
                })).ConfigureAwait(false);

                var carouselMessage = new Message.Types.InteractiveMessage.Types.CarouselMessage { MessageVersion = carousel.MessageVersion ?? 1 };
                carouselMessage.Cards.AddRange(cards);
                if (carousel.CardType != null) carouselMessage.CarouselCardType = carousel.CardType.Value;
                message.CarouselMessage = carouselMessage;
            }

            return message;
        }

        private sealed record HeaderMedia(Message.Types.ButtonsMessage.Types.HeaderType Type, Message? Media);

        private static async Task<HeaderMedia?> BuildHeaderMedia(ButtonsHeader header, InteractiveMediaPreparer prepareMedia)
        {
            var count = new object?[] { header.Image, header.Video, header.Document, header.Location }.Count(m => m != null);
            if (count > 1)
            {
                throw Bad("A header can carry only one of image, video, document or location");
            }

            if (header.Image != null)
            {
                var m = await prepareMedia(new ImageMessageContent { Image = header.Image }).ConfigureAwait(false);
                return new HeaderMedia(Message.Types.ButtonsMessage.Types.HeaderType.Image, new Message { ImageMessage = m.ImageMessage });
            }

            if (header.Video != null)
            {
                var m = await prepareMedia(new VideoMessageContent { Video = header.Video }).ConfigureAwait(false);
                return new HeaderMedia(Message.Types.ButtonsMessage.Types.HeaderType.Video, new Message { VideoMessage = m.VideoMessage });
            }

            if (header.Document != null)
            {
                if (string.IsNullOrEmpty(header.Mimetype))
                {
                    throw Bad("A document header needs a mimetype");
                }

                var m = await prepareMedia(new DocumentMessageContent { Document = header.Document, Mimetype = header.Mimetype, FileName = header.FileName! }).ConfigureAwait(false);
                return new HeaderMedia(Message.Types.ButtonsMessage.Types.HeaderType.Document, new Message { DocumentMessage = m.DocumentMessage });
            }

            if (header.Location != null)
            {
                return new HeaderMedia(Message.Types.ButtonsMessage.Types.HeaderType.Location, new Message { LocationMessage = header.Location });
            }

            return null;
        }

        /// <summary>Builds a <c>buttonsMessage</c> with reply buttons (Baileys <c>buildButtonsMessage</c>).</summary>
        public static async Task<Message.Types.ButtonsMessage> BuildButtonsMessage(ReplyButtonsOptions options, InteractiveMediaPreparer prepareMedia)
        {
            var message = new Message.Types.ButtonsMessage
            {
                ContentText = options.Body,
                // WA Web shows nothing for a buttons message whose headerType is UNKNOWN
                HeaderType = Message.Types.ButtonsMessage.Types.HeaderType.Empty,
            };
            if (options.Footer != null) message.FooterText = options.Footer;
            message.Buttons.AddRange(BuildReplyButtons(options.Buttons));

            var header = options.Header != null ? await BuildHeaderMedia(options.Header, prepareMedia).ConfigureAwait(false) : null;
            if (header != null)
            {
                var media = header.Media!;
                if (media.ImageMessage != null) message.ImageMessage = media.ImageMessage;
                if (media.VideoMessage != null) message.VideoMessage = media.VideoMessage;
                if (media.DocumentMessage != null) message.DocumentMessage = media.DocumentMessage;
                if (media.LocationMessage != null) message.LocationMessage = media.LocationMessage;
                message.HeaderType = header.Type;
            }
            else if (!string.IsNullOrEmpty(options.Header?.Title))
            {
                message.Text = options.Header!.Title;
                message.HeaderType = Message.Types.ButtonsMessage.Types.HeaderType.Text;
            }

            return message;
        }

        /// <summary>Builds a <c>templateMessage</c> with a hydrated four-row template (Baileys <c>buildTemplateMessage</c>).</summary>
        public static async Task<Message.Types.TemplateMessage> BuildTemplateMessage(TemplateOptions options, InteractiveMediaPreparer prepareMedia)
        {
            var template = new Message.Types.TemplateMessage.Types.HydratedFourRowTemplate { HydratedContentText = options.Body };
            if (options.Footer != null) template.HydratedFooterText = options.Footer;
            template.HydratedButtons.AddRange(BuildTemplateButtons(options.Buttons));
            if (options.TemplateId != null) template.TemplateId = options.TemplateId;

            var header = options.Header != null ? await BuildHeaderMedia(options.Header, prepareMedia).ConfigureAwait(false) : null;
            if (header != null)
            {
                var media = header.Media!;
                if (media.ImageMessage != null) template.ImageMessage = media.ImageMessage;
                if (media.VideoMessage != null) template.VideoMessage = media.VideoMessage;
                if (media.DocumentMessage != null) template.DocumentMessage = media.DocumentMessage;
                if (media.LocationMessage != null) template.LocationMessage = media.LocationMessage;
            }
            else if (!string.IsNullOrEmpty(options.Header?.Title))
            {
                template.HydratedTitleText = options.Header!.Title;
            }

            // WA Web reads hydratedTemplate first and falls back to hydratedFourRowTemplate
            var message = new Message.Types.TemplateMessage { HydratedTemplate = template, HydratedFourRowTemplate = template.Clone() };
            if (options.TemplateId != null) message.TemplateId = options.TemplateId;
            return message;
        }

        /// <summary>Builds a single-select <c>listMessage</c> (Baileys <c>buildListMessage</c>).</summary>
        public static Message.Types.ListMessage BuildListMessage(ListOptions options)
        {
            var message = new Message.Types.ListMessage
            {
                Description = options.Body,
                ButtonText = options.ButtonText,
                ListType = Message.Types.ListMessage.Types.ListType.SingleSelect,
            };
            if (options.Title != null) message.Title = options.Title;
            if (options.Footer != null) message.FooterText = options.Footer;
            message.Sections.AddRange(BuildListSections(options.Sections));
            return message;
        }

        /// <summary>Builds <c>buttonsMessage.buttons</c> from reply buttons (Baileys <c>buildReplyButtons</c>).</summary>
        public static List<Message.Types.ButtonsMessage.Types.Button> BuildReplyButtons(IReadOnlyList<ReplyButton> buttons)
        {
            if (buttons.Count == 0)
            {
                throw Bad("buttons must not be empty");
            }

            return buttons.Select(button =>
            {
                if (button.Raw == null)
                {
                    return new Message.Types.ButtonsMessage.Types.Button
                    {
                        ButtonId = button.Id!,
                        ButtonText = new Message.Types.ButtonsMessage.Types.Button.Types.ButtonText { DisplayText = button.Text! },
                        Type = Message.Types.ButtonsMessage.Types.Button.Types.Type.Response,
                    };
                }

                // { type: RESPONSE, ...button }
                var raw = button.Raw.Clone();
                if (!raw.HasType) raw.Type = Message.Types.ButtonsMessage.Types.Button.Types.Type.Response;
                return raw;
            }).ToList();
        }

        /// <summary>Builds <c>hydratedButtons</c> from template buttons (Baileys <c>buildTemplateButtons</c>).</summary>
        public static List<HydratedTemplateButton> BuildTemplateButtons(IReadOnlyList<Types.Sending.Interactive.TemplateMessageButton> buttons)
        {
            if (buttons.Count == 0)
            {
                throw Bad("templateButtons must not be empty");
            }

            return buttons.Select((button, index) =>
            {
                var i = (uint)index;
                switch (button)
                {
                    case TemplateRawButton rawButton:
                        // { index, ...button }
                        var raw = rawButton.Raw.Clone();
                        if (!raw.HasIndex) raw.Index = i;
                        return raw;
                    case TemplateQuickReplyButton quick:
                        return new HydratedTemplateButton { Index = i, QuickReplyButton = new HydratedTemplateButton.Types.HydratedQuickReplyButton { DisplayText = quick.Text, Id = quick.Id } };
                    case TemplateUrlButton url:
                        return new HydratedTemplateButton { Index = i, UrlButton = new HydratedTemplateButton.Types.HydratedURLButton { DisplayText = url.Text, Url = url.Link } };
                    case TemplateCallButton call:
                        return new HydratedTemplateButton { Index = i, CallButton = new HydratedTemplateButton.Types.HydratedCallButton { DisplayText = call.Text, PhoneNumber = call.PhoneNumber } };
                    default:
                        throw Bad("Unknown template button " + button?.GetType().Name);
                }
            }).ToList();
        }

        /// <summary>Builds <c>listMessage.sections</c> from list sections (Baileys <c>buildListSections</c>).</summary>
        public static List<Message.Types.ListMessage.Types.Section> BuildListSections(IReadOnlyList<ListSection> sections)
        {
            if (!sections.Any(s => s.Rows.Count > 0))
            {
                throw Bad("A list needs at least one row");
            }

            return sections.Select(section =>
            {
                var result = new Message.Types.ListMessage.Types.Section();
                if (section.Title != null) result.Title = section.Title;
                result.Rows.AddRange(section.Rows.Select(row =>
                {
                    // the proto shape and the id shape produce the same fields
                    var r = new Message.Types.ListMessage.Types.Row();
                    var id = row.Raw != null ? (row.Raw.HasRowId ? row.Raw.RowId : null) : row.Id;
                    var title = row.Raw != null ? (row.Raw.HasTitle ? row.Raw.Title : null) : row.Title;
                    var description = row.Raw != null ? (row.Raw.HasDescription ? row.Raw.Description : null) : row.Description;
                    if (id != null) r.RowId = id;
                    if (title != null) r.Title = title;
                    if (description != null) r.Description = description;
                    return r;
                }));
                return result;
            }).ToList();
        }

        /// <summary>Builds an <c>interactiveResponseMessage</c> answering a native flow (Baileys <c>buildNativeFlowResponse</c>).</summary>
        public static Message.Types.InteractiveResponseMessage BuildNativeFlowResponse(NativeFlowResponseOptions options)
            => new()
            {
                Body = new Message.Types.InteractiveResponseMessage.Types.Body { Text = options.Body ?? "" },
                NativeFlowResponseMessage = new Message.Types.InteractiveResponseMessage.Types.NativeFlowResponseMessage
                {
                    Name = options.Name,
                    ParamsJson = options.ParamsJson ?? JsJson.Stringify(options.Params ?? new Dictionary<string, object?>()),
                    Version = options.Version ?? 1,
                },
            };

        /// <summary>
        /// Reads the choice a user made on buttons, a list, a template, a carousel or a native flow (Baileys <c>getInteractiveResponse</c>).
        /// Returns null when the message is not such a reply.
        /// </summary>
        public static InteractiveResponse? GetInteractiveResponse(WebMessageInfo? message) => message == null ? null : GetInteractiveResponse(message.Message);

        /// <inheritdoc cref="GetInteractiveResponse(WebMessageInfo?)"/>
        public static InteractiveResponse? GetInteractiveResponse(Message? message)
        {
            var content = Unwrap(message);
            if (content == null)
            {
                return null;
            }

            static string? QuotedId(ContextInfo? ci) => ci != null && ci.HasStanzaId ? ci.StanzaId : null;
            static string? QuotedParticipant(ContextInfo? ci) => ci != null && ci.HasParticipant ? ci.Participant : null;

            if (content.ButtonsResponseMessage is { } buttons)
            {
                return new ButtonsInteractiveResponse
                {
                    Id = buttons.HasSelectedButtonId ? buttons.SelectedButtonId : "",
                    Text = buttons.HasSelectedDisplayText ? buttons.SelectedDisplayText : "",
                    QuotedId = QuotedId(buttons.ContextInfo),
                    QuotedParticipant = QuotedParticipant(buttons.ContextInfo),
                };
            }

            if (content.TemplateButtonReplyMessage is { } template)
            {
                return new TemplateInteractiveResponse
                {
                    Id = template.HasSelectedId ? template.SelectedId : "",
                    Text = template.HasSelectedDisplayText ? template.SelectedDisplayText : "",
                    Index = template.HasSelectedIndex ? template.SelectedIndex : 0,
                    CarouselCardIndex = template.HasSelectedCarouselCardIndex ? template.SelectedCarouselCardIndex : null,
                    QuotedId = QuotedId(template.ContextInfo),
                    QuotedParticipant = QuotedParticipant(template.ContextInfo),
                };
            }

            if (content.ListResponseMessage is { } list)
            {
                return new ListInteractiveResponse
                {
                    Id = list.SingleSelectReply is { HasSelectedRowId: true } reply ? reply.SelectedRowId : "",
                    Title = list.HasTitle ? list.Title : "",
                    Description = list.HasDescription ? list.Description : null,
                    QuotedId = QuotedId(list.ContextInfo),
                    QuotedParticipant = QuotedParticipant(list.ContextInfo),
                };
            }

            if (content.InteractiveResponseMessage is { } interactive)
            {
                var flow = interactive.NativeFlowResponseMessage;
                var paramsJson = flow != null && flow.HasParamsJson ? flow.ParamsJson : null;
                JsonElement? parsed = null;
                string? id = null;
                if (!string.IsNullOrEmpty(paramsJson))
                {
                    try
                    {
                        parsed = JsonDocument.Parse(paramsJson).RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        parsed = null;
                    }
                }

                if (parsed is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    id = idProp.GetString();
                }

                return new NativeFlowInteractiveResponse
                {
                    Name = flow != null && flow.HasName ? flow.Name : "",
                    Version = flow != null && flow.HasVersion ? flow.Version : null,
                    ParamsJson = paramsJson,
                    Params = parsed,
                    Id = id,
                    Text = interactive.Body is { HasText: true } body ? body.Text : "",
                    QuotedId = QuotedId(interactive.ContextInfo),
                    QuotedParticipant = QuotedParticipant(interactive.ContextInfo),
                };
            }

            return null;
        }
    }
}
