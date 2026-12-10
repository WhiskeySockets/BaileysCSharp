using Proto;

namespace BaileysCSharp.Core.Types.Messages
{
    /// <summary>Baileys <c>SendGroupHistoryOptions</c>: options of <c>SendGroupHistory</c>.</summary>
    public class SendGroupHistoryOptions
    {
        /// <summary>
        /// Send the <c>MessageHistoryNotice</c> to the whole group after the bundle is acknowledged, so other members know these receivers already got
        /// the history (default true, as WA Web).
        /// </summary>
        public bool SendNotice { get; set; } = true;

        /// <summary>Maximum number of messages in the bundle (default and WA Web limit: 100; larger values are capped).</summary>
        public int? Limit { get; set; }

        /// <summary>Only share messages newer than this many seconds (default and WA Web limit: 30 days; larger values are capped).</summary>
        public double? TimeLimitSeconds { get; set; }

        /// <summary>Timeout for the bundle upload.</summary>
        public ulong? MediaUploadTimeoutMs { get; set; }

        /// <summary>
        /// Messages currently pinned in the group, most recently pinned first. A pin older than the time window goes in as an out-of-window pin, as
        /// WA Web does (text-like messages only).
        /// </summary>
        public List<WebMessageInfo>? PinnedMessages { get; set; }

        /// <summary>
        /// Comments on the shared messages, sent in the bundle's <c>commentMessages</c> (WA Web does not fill this yet). Comments whose
        /// <c>commentMetadata.commentParentKey</c> is not a bundled message are left out.
        /// </summary>
        public List<WebMessageInfo>? CommentMessages { get; set; }

        /// <summary>The chat theme message, sent as the bundle's <c>themeMessage</c> (WA Web does not fill this yet).</summary>
        public WebMessageInfo? ThemeMessage { get; set; }

        /// <summary>
        /// Options added to shared polls: messages with <c>message.pollAddOptionMessage</c> and a
        /// <c>messageContextInfo.messageAssociation.parentMessageKey</c> pointing at the poll. They go into the bundle's poll add-option lists.
        /// </summary>
        public List<WebMessageInfo>? PollAddOptionMessages { get; set; }
    }

    /// <summary>Baileys <c>SendGroupHistoryResult</c>: the result of <c>SendGroupHistory</c>.</summary>
    public class SendGroupHistoryResult
    {
        /// <summary>The <c>MessageHistoryBundle</c> message, sent only to the receivers and my other devices.</summary>
        public WebMessageInfo Bundle { get; set; } = null!;

        /// <summary>The <c>MessageHistoryNotice</c> message sent to the group, unless <c>SendNotice</c> was false or it failed.</summary>
        public WebMessageInfo? Notice { get; set; }

        /// <summary>
        /// Set when the server accepted the bundle but relaying the notice failed. Only errors seen while relaying are reported; the notice's own
        /// server ack is not awaited.
        /// </summary>
        public Exception? NoticeError { get; set; }

        /// <summary>
        /// Keys of the in-window messages that went into the bundle, newest first. Out-of-window pins, comments, the theme and poll add-option
        /// messages are not listed.
        /// </summary>
        public List<MessageKey> SharedMessageKeys { get; set; } = new();
    }
}
