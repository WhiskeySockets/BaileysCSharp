using Proto;
using static Proto.Message.Types;

namespace BaileysCSharp.Core.Types.Sending.Interactive
{
    // Port of Baileys Types/Interactive.ts. Optional fields are null when unset (JS undefined).

    /// <summary>
    /// Header of an interactive message or carousel card. Set at most one of <see cref="Image"/>, <see cref="Video"/>,
    /// <see cref="Document"/> or <see cref="Location"/>.
    /// </summary>
    public class InteractiveHeader
    {
        public string? Title { get; set; }
        public string? Subtitle { get; set; }

        /// <summary>JPEG thumbnail shown when the header has no media.</summary>
        public byte[]? JpegThumbnail { get; set; }
        public Stream? Image { get; set; }
        public Stream? Video { get; set; }
        public Stream? Document { get; set; }

        /// <summary>MIME type of <see cref="Document"/>.</summary>
        public string? Mimetype { get; set; }

        /// <summary>File name of <see cref="Document"/>.</summary>
        public string? FileName { get; set; }

        /// <summary>WA Web ignores location headers; the phone apps show them.</summary>
        public LocationMessage? Location { get; set; }
    }

    /// <summary>Header of a buttons or template message: a title or one media item (<c>subtitle</c> and <c>jpegThumbnail</c> are not used).</summary>
    public class ButtonsHeader
    {
        public string? Title { get; set; }
        public Stream? Image { get; set; }
        public Stream? Video { get; set; }
        public Stream? Document { get; set; }
        public string? Mimetype { get; set; }
        public string? FileName { get; set; }
        public LocationMessage? Location { get; set; }
    }

    /// <summary>One row of a <c>single_select</c> native flow button.</summary>
    public class NativeFlowListRow
    {
        public NativeFlowListRow() { }
        public NativeFlowListRow(string id, string title, string? description = null, string? header = null)
        {
            Id = id;
            Title = title;
            Description = description;
            Header = header;
        }

        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Description { get; set; }
        public string? Header { get; set; }
    }

    public class NativeFlowListSection
    {
        public string? Title { get; set; }
        public string? HighlightLabel { get; set; }
        public List<NativeFlowListRow> Rows { get; set; } = new();
    }

    /// <summary>
    /// A native flow button. The factory methods build <c>buttonParamsJson</c> the way Baileys does; use <see cref="Custom(string, string?)"/> for any
    /// other flow, for example <c>review_and_pay</c> or <c>galaxy_message</c>.
    /// WhatsApp shows either quick replies only (up to 10) or call-to-action buttons only (up to 3); mixing the two makes a message unrenderable.
    /// </summary>
    public abstract class NativeFlowButton
    {
        public static QuickReplyButton QuickReply(string id, string text) => new() { Id = id, Text = text };
        public static CtaUrlButton CtaUrl(string text, string url, string? merchantUrl = null) => new() { Text = text, Url = url, MerchantUrl = merchantUrl };
        public static CtaCallButton CtaCall(string text, string phoneNumber) => new() { Text = text, PhoneNumber = phoneNumber };
        public static CtaCopyButton CtaCopy(string text, string code) => new() { Text = text, Code = code };

        /// <summary>Shown only by the phone apps; WA Web asks the user to open the phone.</summary>
        public static SingleSelectButton SingleSelect(string title, params NativeFlowListSection[] sections) => new() { Title = title, Sections = sections.ToList() };

        /// <summary>Shown only by the phone apps; WA Web asks the user to open the phone.</summary>
        public static SendLocationButton SendLocation(string? text = null) => new() { Text = text };

        /// <summary>Any other flow, with ready made <c>buttonParamsJson</c> (defaults to <c>{}</c>).</summary>
        public static CustomNativeFlowButton Custom(string name, string? buttonParamsJson = null) => new() { Name = name, ButtonParamsJson = buttonParamsJson };

        /// <summary>Any other flow, with parameters serialised like <c>JSON.stringify</c>.</summary>
        public static CustomNativeFlowButton Custom(string name, IDictionary<string, object?> @params) => new() { Name = name, Params = @params };
    }

    public sealed class QuickReplyButton : NativeFlowButton
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
    }

    public sealed class CtaUrlButton : NativeFlowButton
    {
        public string Text { get; set; } = "";
        public string Url { get; set; } = "";
        public string? MerchantUrl { get; set; }
    }

    public sealed class CtaCallButton : NativeFlowButton
    {
        public string Text { get; set; } = "";
        public string PhoneNumber { get; set; } = "";
    }

    public sealed class CtaCopyButton : NativeFlowButton
    {
        public string Text { get; set; } = "";
        public string Code { get; set; } = "";
    }

    public sealed class SingleSelectButton : NativeFlowButton
    {
        public string Title { get; set; } = "";
        public List<NativeFlowListSection> Sections { get; set; } = new();
    }

    public sealed class SendLocationButton : NativeFlowButton
    {
        public string? Text { get; set; }
    }

    public sealed class CustomNativeFlowButton : NativeFlowButton
    {
        public string Name { get; set; } = "";
        public string? ButtonParamsJson { get; set; }
        public IDictionary<string, object?>? Params { get; set; }
    }

    public class NativeFlowOptions
    {
        public List<NativeFlowButton> Buttons { get; set; } = new();
        public string? MessageParamsJson { get; set; }

        /// <summary>WhatsApp renders only version 1. Defaults to 1.</summary>
        public int? MessageVersion { get; set; }
    }

    /// <summary>A card of a carousel. The header must carry an image or a video.</summary>
    public class InteractiveCarouselCard
    {
        public InteractiveHeader Header { get; set; } = new();
        public string? Body { get; set; }
        public string? Footer { get; set; }
        public List<NativeFlowButton> Buttons { get; set; } = new();
    }

    public class InteractiveCarouselOptions
    {
        public List<InteractiveCarouselCard> Cards { get; set; } = new();
        public InteractiveMessage.Types.CarouselMessage.Types.CarouselCardType? CardType { get; set; }

        /// <summary>WhatsApp renders only version 1. Defaults to 1.</summary>
        public int? MessageVersion { get; set; }
    }

    /// <summary>An <c>interactiveMessage</c>. Set exactly one of <see cref="NativeFlow"/> or <see cref="Carousel"/>.</summary>
    public class InteractiveMessageOptions
    {
        public string? Body { get; set; }
        public string? Footer { get; set; }
        public InteractiveHeader? Header { get; set; }
        public NativeFlowOptions? NativeFlow { get; set; }
        public InteractiveCarouselOptions? Carousel { get; set; }
    }

    /// <summary>A reply button of a buttons message: an id and text, or the proto shape.</summary>
    public class ReplyButton
    {
        public ReplyButton(string id, string text)
        {
            Id = id;
            Text = text;
        }

        public ReplyButton(ButtonsMessage.Types.Button raw) => Raw = raw;

        public string? Id { get; }
        public string? Text { get; }

        /// <summary>The proto shape, used as is (type defaults to RESPONSE).</summary>
        public ButtonsMessage.Types.Button? Raw { get; }

        public static implicit operator ReplyButton(ButtonsMessage.Types.Button raw) => new(raw);
    }

    /// <summary>A button of a template message: build one with the factories, or wrap the proto shape.</summary>
    public abstract class TemplateMessageButton
    {
        public static TemplateMessageButton QuickReply(string id, string text) => new TemplateQuickReplyButton { Id = id, Text = text };
        public static TemplateMessageButton Url(string text, string url) => new TemplateUrlButton { Text = text, Link = url };
        public static TemplateMessageButton Call(string text, string phoneNumber) => new TemplateCallButton { Text = text, PhoneNumber = phoneNumber };

        /// <summary>The proto shape; its own <c>index</c> wins over the position in the list.</summary>
        public static TemplateMessageButton FromProto(HydratedTemplateButton raw) => new TemplateRawButton { Raw = raw };

        public static implicit operator TemplateMessageButton(HydratedTemplateButton raw) => FromProto(raw);
    }

    public sealed class TemplateQuickReplyButton : TemplateMessageButton
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
    }

    public sealed class TemplateUrlButton : TemplateMessageButton
    {
        public string Text { get; set; } = "";
        public string Link { get; set; } = "";
    }

    public sealed class TemplateCallButton : TemplateMessageButton
    {
        public string Text { get; set; } = "";
        public string PhoneNumber { get; set; } = "";
    }

    public sealed class TemplateRawButton : TemplateMessageButton
    {
        public HydratedTemplateButton Raw { get; set; } = new();
    }

    /// <summary>A row of a list message: an id, title and description, or the proto shape (<c>rowId</c>).</summary>
    public class ListRow
    {
        public ListRow(string id, string title, string? description = null)
        {
            Id = id;
            Title = title;
            Description = description;
        }

        public ListRow(ListMessage.Types.Row raw) => Raw = raw;

        public string? Id { get; }
        public string? Title { get; }
        public string? Description { get; }
        public ListMessage.Types.Row? Raw { get; }

        public static implicit operator ListRow(ListMessage.Types.Row raw) => new(raw);
    }

    public class ListSection
    {
        public string? Title { get; set; }
        public List<ListRow> Rows { get; set; } = new();
    }

    public class ReplyButtonsOptions
    {
        /// <summary>Main text, or the caption of the header media.</summary>
        public string Body { get; set; } = "";
        public string? Footer { get; set; }
        public ButtonsHeader? Header { get; set; }
        public List<ReplyButton> Buttons { get; set; } = new();
    }

    public class TemplateOptions
    {
        /// <summary>Main text, or the caption of the header media.</summary>
        public string Body { get; set; } = "";
        public string? Footer { get; set; }
        public ButtonsHeader? Header { get; set; }
        public List<TemplateMessageButton> Buttons { get; set; } = new();
        public string? TemplateId { get; set; }
    }

    public class ListOptions
    {
        /// <summary>Main text.</summary>
        public string Body { get; set; } = "";

        /// <summary>Label of the button that opens the list.</summary>
        public string ButtonText { get; set; } = "";
        public List<ListSection> Sections { get; set; } = new();
        public string? Title { get; set; }
        public string? Footer { get; set; }
    }

    /// <summary>Payload of an <c>interactiveResponseMessage</c> you send in reply to a native flow.</summary>
    public class NativeFlowResponseOptions
    {
        /// <summary>Native flow name, for example <c>galaxy_message</c>.</summary>
        public string Name { get; set; } = "";

        /// <summary>Serialised like <c>JSON.stringify</c> when <see cref="ParamsJson"/> is not set.</summary>
        public IDictionary<string, object?>? Params { get; set; }
        public string? ParamsJson { get; set; }

        /// <summary>Defaults to 1.</summary>
        public int? Version { get; set; }

        /// <summary>Text shown in the reply bubble.</summary>
        public string? Body { get; set; }
    }

    /// <summary>Baileys <c>ButtonReplyInfo</c>.</summary>
    public class ButtonReplyInfo
    {
        public string DisplayText { get; set; } = "";
        public string Id { get; set; } = "";
        public uint Index { get; set; }

        /// <summary>Index of the carousel card whose button was pressed (template replies only).</summary>
        public uint? CarouselCardIndex { get; set; }
    }

    public enum ButtonReplyType
    {
        Template,
        Plain,
    }

    /// <summary>A reply to buttons, a list, a template or a native flow, normalised by <c>InteractiveMessageUtil.GetInteractiveResponse</c>.</summary>
    public abstract class InteractiveResponse
    {
        /// <summary>ID of the message that was answered (<c>contextInfo.stanzaId</c>).</summary>
        public string? QuotedId { get; set; }

        /// <summary>Author of the answered message in groups (<c>contextInfo.participant</c>).</summary>
        public string? QuotedParticipant { get; set; }
    }

    /// <summary>Reply to a buttons message.</summary>
    public sealed class ButtonsInteractiveResponse : InteractiveResponse
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
    }

    /// <summary>Reply to a quick reply of a template, interactive message or carousel card.</summary>
    public sealed class TemplateInteractiveResponse : InteractiveResponse
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public uint Index { get; set; }
        public uint? CarouselCardIndex { get; set; }
    }

    /// <summary>Reply to a list message.</summary>
    public sealed class ListInteractiveResponse : InteractiveResponse
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Description { get; set; }
    }

    /// <summary>An <c>interactiveResponseMessage</c>.</summary>
    public sealed class NativeFlowInteractiveResponse : InteractiveResponse
    {
        public string Name { get; set; } = "";
        public int? Version { get; set; }
        public string? ParamsJson { get; set; }

        /// <summary><see cref="ParamsJson"/> parsed, or null when it is missing or not valid JSON.</summary>
        public System.Text.Json.JsonElement? Params { get; set; }

        /// <summary><c>params.id</c> when it is a string, as sent for <c>single_select</c> rows.</summary>
        public string? Id { get; set; }
        public string Text { get; set; } = "";
    }
}
