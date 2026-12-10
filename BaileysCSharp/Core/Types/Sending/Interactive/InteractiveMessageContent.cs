using BaileysCSharp.Core.Types.Sending.Interfaces;
using Proto;

namespace BaileysCSharp.Core.Types.Sending.Interactive
{
    // Message content models of Baileys' interactive messages (ButtonsMessageContent, TemplateMessageContent, ListMessageContent,
    // InteractiveMessageContent, nativeFlowResponse, buttonReply). Send them with WASocket.SendMessage.

    /// <summary>An <c>interactiveMessage</c> with native flow buttons or a carousel.</summary>
    public class InteractiveMessageContent : AnyMessageContent, IMentionable, IViewOnce
    {
        public InteractiveMessageOptions Interactive { get; set; } = new();
        public ContextInfo? ContextInfo { get; set; }
        public string[] Mentions { get; set; } = Array.Empty<string>();
        public bool ViewOnce { get; set; }
    }

    /// <summary>A <c>buttonsMessage</c> with reply buttons (Baileys <c>replyButtons</c>).</summary>
    public class ReplyButtonsMessageContent : AnyMessageContent, IMentionable, IViewOnce
    {
        public ReplyButtonsOptions ReplyButtons { get; set; } = new();
        public ContextInfo? ContextInfo { get; set; }
        public string[] Mentions { get; set; } = Array.Empty<string>();
        public bool ViewOnce { get; set; }
    }

    /// <summary>
    /// A <c>templateMessage</c> with a hydrated four-row template. WhatsApp shows templates only when they come from the Business API, so recipients
    /// usually see nothing. Prefer <see cref="InteractiveMessageContent"/>.
    /// </summary>
    public class TemplateMessageContent : AnyMessageContent, IMentionable, IViewOnce
    {
        public TemplateOptions Template { get; set; } = new();
        public ContextInfo? ContextInfo { get; set; }
        public string[] Mentions { get; set; } = Array.Empty<string>();
        public bool ViewOnce { get; set; }
    }

    /// <summary>A single-select <c>listMessage</c>. Recipients reply with a <c>listResponseMessage</c>.</summary>
    public class ListMessageContent : AnyMessageContent, IMentionable, IViewOnce
    {
        public ListOptions List { get; set; } = new();
        public ContextInfo? ContextInfo { get; set; }
        public string[] Mentions { get; set; } = Array.Empty<string>();
        public bool ViewOnce { get; set; }
    }

    /// <summary>Answers a native flow with an <c>interactiveResponseMessage</c>.</summary>
    public class NativeFlowResponseMessageContent : AnyMessageContent, IViewOnce
    {
        public NativeFlowResponseOptions NativeFlowResponse { get; set; } = new();
        public ContextInfo? ContextInfo { get; set; }
        public bool ViewOnce { get; set; }
    }

    /// <summary>Replies to buttons (<see cref="ButtonReplyType.Plain"/>) or to a template / interactive quick reply (<see cref="ButtonReplyType.Template"/>).</summary>
    public class ButtonReplyMessageContent : AnyMessageContent, IViewOnce
    {
        public ButtonReplyInfo ButtonReply { get; set; } = new();
        public ButtonReplyType Type { get; set; }
        public bool ViewOnce { get; set; }
    }
}
