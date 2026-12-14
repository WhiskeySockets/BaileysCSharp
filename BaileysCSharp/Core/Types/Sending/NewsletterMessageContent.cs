using Proto;

namespace BaileysCSharp.Core.Types.Sending
{
    /// <summary>Content <c>SendNewsletterMessage</c> can send to a newsletter (channel).</summary>
    public interface INewsletterMessageContent
    {
    }

    public class NewsletterTextMessage : INewsletterMessageContent
    {
        public string Text { get; set; }
    }

    /// <summary>The kinds of media a channel accepts. The kind picks the upload path (<c>/newsletter/newsletter-{kind}</c>, documents use <c>/mms/document</c>).</summary>
    public enum NewsletterMediaKind
    {
        Image,
        Video,
        /// <summary>A video note (<c>ptvMessage</c>).</summary>
        Ptv,
        /// <summary>A looping video (<c>videoMessage</c> with <c>gifPlayback</c>).</summary>
        Gif,
        Audio,
        /// <summary>A voice note (<c>audioMessage</c> with <c>ptt</c>).</summary>
        Ptt,
        Sticker,
        Document,
    }

    /// <summary>Media for a channel. Channel media is not encrypted: the stream is uploaded as it is and the upload returns a handle the publish stanza carries.</summary>
    public class NewsletterMediaMessage : INewsletterMessageContent, Interfaces.IAssociable
    {
        public NewsletterMediaKind Kind { get; set; }
        /// <summary>The file. A seekable stream is read twice (hash, upload) from its start; any other stream is first copied to a temporary file.</summary>
        public Stream Media { get; set; } = Stream.Null;
        public string? Mimetype { get; set; }
        public string? Caption { get; set; }
        public string? FileName { get; set; }
        /// <summary>Duration in seconds. Read from the file when not set (audio, video, gif); so are <see cref="Width"/> and <see cref="Height"/> of a video.</summary>
        public uint? Seconds { get; set; }
        public uint? Width { get; set; }
        public uint? Height { get; set; }
        /// <summary>Sticker only: whether the WebP is animated. Detected from the file when not set; an explicit value wins.</summary>
        public bool? IsAnimated { get; set; }
        public byte[]? JpegThumbnail { get; set; }
        public ContextInfo? ContextInfo { get; set; }

        /// <summary>Baileys <c>association</c>: links the media to a previously sent post (the poll of an image poll option, the original of an HD copy, an album parent). Sent with <c>&lt;meta message_association_type&gt;</c>.</summary>
        public MessageAssociationOptions? Association { get; set; }

        /// <summary>Key of the parent album message (deprecated upstream: use <see cref="Association"/> with <c>MEDIA_ALBUM</c>); setting both throws.</summary>
        public MessageKey? AlbumParentKey { get; set; }
    }

    public enum NewsletterPollContentType
    {
        Text,
        Image,
    }

    public class NewsletterPollMessage : INewsletterMessageContent
    {
        public string Name { get; set; } = "";
        public List<string> Values { get; set; } = new();
        public uint SelectableCount { get; set; } = 1;
        public NewsletterPollContentType ContentType { get; set; }

        /// <summary>Required for an image poll: the SHA-256 digest (32 bytes) of each option image, in the order of <see cref="Values"/>. Send each option image with a <c>MEDIA_POLL</c> association to the poll.</summary>
        public List<byte[]>? OptionImageHashes { get; set; }
    }

    /// <summary>Edits a text post of a channel. <see cref="Key"/> is the key of the post (its <c>Id</c>, the channel jid as <c>RemoteJid</c>).</summary>
    public class NewsletterEditMessage : INewsletterMessageContent
    {
        public MessageKey Key { get; set; } = new();
        public string Text { get; set; } = "";
    }

    /// <summary>
    /// Deletes a post of a channel. The key needs the <c>ServerId</c> of the post (the key returned by the send once the server acknowledged it, or
    /// the one of a <c>messages.update</c>); a post of this session is found by its id too.
    /// </summary>
    public class NewsletterRevokeMessage : INewsletterMessageContent
    {
        public MessageKey Key { get; set; } = new();
    }

    public class NewsletterSendOptions
    {
        /// <summary>Baileys <c>newsletterSubscriberOnly</c>: marks the post <c>is_wamo_sub</c> (for subscribers only).</summary>
        public bool SubscriberOnly { get; set; }

        /// <summary>
        /// Wait for the server's ack of the post (rejecting on an error ack, timing out with <c>408</c>) and return its <c>server_id</c> on the key.
        /// Baileys does not wait for the ack of a post (only of an edit or delete); the id is then learned from the <c>messages.update</c>.
        /// </summary>
        public bool AwaitServerAck { get; set; }

        /// <summary>The idle timeout of the media upload (default 60 s).</summary>
        public ulong? MediaUploadTimeoutMs { get; set; }

        /// <summary>Use this message id instead of a generated one.</summary>
        public string? MessageId { get; set; }
    }
}
