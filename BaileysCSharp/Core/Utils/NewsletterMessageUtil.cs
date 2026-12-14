using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Interfaces;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>The upload a channel media payload was uploaded to and the handle that upload returned (Baileys <c>NewsletterMediaHandle</c>).</summary>
    public sealed record NewsletterMediaHandle(string Handle, string? DirectPath, string? Url);

    /// <summary>
    /// Baileys <c>newsletter-media.ts</c>: the upload handle belongs to the publish stanza and has no protobuf field, so it is kept by the
    /// media payload object (it survives the wrapper creation around it). The upload paths are recorded so a handle is not reused after the
    /// payload's upload changed.
    /// </summary>
    public static class NewsletterMediaHandles
    {
        private static readonly ConditionalWeakTable<object, NewsletterMediaHandle> Handles = new();

        /// <summary>The <c>url</c> and <c>directPath</c> of a media payload (empty means none).</summary>
        private static (string? DirectPath, string? Url) UploadPaths(object payload)
        {
            (string DirectPath, string Url) paths = payload switch
            {
                Message.Types.ImageMessage m => (m.DirectPath, m.Url),
                Message.Types.VideoMessage m => (m.DirectPath, m.Url),
                Message.Types.AudioMessage m => (m.DirectPath, m.Url),
                Message.Types.DocumentMessage m => (m.DirectPath, m.Url),
                Message.Types.StickerMessage m => (m.DirectPath, m.Url),
                _ => ("", ""),
            };
            return (string.IsNullOrEmpty(paths.DirectPath) ? null : paths.DirectPath, string.IsNullOrEmpty(paths.Url) ? null : paths.Url);
        }

        public static void Register(object payload, string handle)
        {
            var (directPath, url) = UploadPaths(payload);
            Handles.AddOrUpdate(payload, new NewsletterMediaHandle(handle, directPath, url));
        }

        public static NewsletterMediaHandle? Get(object? payload)
            => payload != null && Handles.TryGetValue(payload, out var entry) ? entry : null;

        /// <summary>True when <paramref name="payload"/> still points at the upload recorded in <paramref name="entry"/> (both paths must match, so a path added or changed after the upload also drops the handle).</summary>
        public static bool IsSameUpload(NewsletterMediaHandle entry, object payload)
        {
            var (directPath, url) = UploadPaths(payload);
            return (entry.DirectPath != null || entry.Url != null) && entry.DirectPath == directPath && entry.Url == url;
        }
    }

    /// <summary>Builds the messages and the stanza of a channel send (Baileys <c>generateWAMessageContent</c> newsletter branches and the newsletter branch of <c>relayMessage</c>).</summary>
    public static class NewsletterMessageUtil
    {
        /// <summary>Baileys <c>NEWSLETTER_MEDIA_TYPES</c>: the media types whose plaintext node carries <c>mediatype</c> and whose stanza type is <c>media</c>.</summary>
        private static readonly HashSet<string> MediaTypes = new(StringComparer.Ordinal)
        {
            "audio", "document", "gif", "image", "ptt", "ptv", "sticker", "url", "vcard", "video",
        };

        public static bool IsNewsletterMediaType(string? mediaType) => !string.IsNullOrEmpty(mediaType) && MediaTypes.Contains(mediaType);

        /// <summary>The upload type of a media kind (the <c>mediaType</c> the upload is given): picks the <c>/newsletter/newsletter-*</c> path.</summary>
        public static string UploadType(NewsletterMediaKind kind) => kind switch
        {
            NewsletterMediaKind.Image => "image",
            NewsletterMediaKind.Video => "video",
            NewsletterMediaKind.Ptv => "ptv",
            NewsletterMediaKind.Gif => "gif",
            NewsletterMediaKind.Audio => "audio",
            NewsletterMediaKind.Ptt => "ptt",
            NewsletterMediaKind.Sticker => "sticker",
            _ => "document",
        };

        private static string DefaultMimetype(NewsletterMediaKind kind) => kind switch
        {
            NewsletterMediaKind.Image => "image/jpeg",
            NewsletterMediaKind.Video or NewsletterMediaKind.Ptv or NewsletterMediaKind.Gif => "video/mp4",
            NewsletterMediaKind.Audio or NewsletterMediaKind.Ptt => "audio/ogg; codecs=opus",
            NewsletterMediaKind.Sticker => "image/webp",
            _ => "application/pdf",
        };

        /// <summary>
        /// Baileys <c>prepareWAMessageMedia</c> newsletter branch: uploads the file as it is (channel media is not encrypted) to the newsletter path of
        /// its kind and returns the media message with the upload's urls, the hash and length of the file. The handle the upload returned is
        /// registered for the media payload.
        /// </summary>
        public static async Task<Message> PrepareMediaAsync(NewsletterMediaMessage content, Func<Stream, MediaUploadOptions, Task<MediaUploadResult>> upload, ulong? timeoutMs, ILogger? logger = null)
        {
            if (content.Media == null || ReferenceEquals(content.Media, Stream.Null))
            {
                throw new Boom("Invalid media type", new BoomData(400));
            }

            Stream source = content.Media;
            FileStream? temp = null;
            try
            {
                if (!source.CanSeek)
                {
                    // the upload rewinds the stream for every host: stage a stream that cannot seek in a temporary file
                    logger?.Info("Preparing raw media for newsletter");
                    temp = new FileStream(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                    await source.CopyToAsync(temp).ConfigureAwait(false);
                    source = temp;
                }

                source.Position = 0;
                byte[] sha;
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                    {
                        hash.AppendData(buffer, 0, read);
                    }
                    sha = hash.GetHashAndReset();
                }
                var length = (ulong)source.Length;
                source.Position = 0;

                // what the receiving client needs to render the media and the caller left out
                var metadata = await ReadMediaMetadataAsync(content, source, logger).ConfigureAwait(false);
                source.Position = 0;

                // channel media is sent unencrypted, so the uploaded file is the original
                var uploaded = await upload(source, new MediaUploadOptions
                {
                    FileEncSha256B64 = Convert.ToBase64String(sha),
                    MediaType = UploadType(content.Kind),
                    TimeOutMs = timeoutMs,
                    Newsletter = true,
                }).ConfigureAwait(false);

                return Build(content, uploaded, sha, length, metadata);
            }
            finally
            {
                if (temp != null)
                {
                    await temp.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>The values <see cref="ReadMediaMetadataAsync"/> filled in for what the caller left out.</summary>
        private readonly record struct MediaMetadata(uint? Seconds, uint? Width, uint? Height, bool? IsAnimated);

        /// <summary>
        /// Baileys <c>addMediaMetadata</c> for a channel upload: the duration of audio, the duration and size of a video or gif (#3083, from the
        /// MP4 header) and whether a sticker is animated (#3085). Values the caller set win; a failure only logs, the send goes on.
        /// </summary>
        private static async Task<MediaMetadata> ReadMediaMetadataAsync(NewsletterMediaMessage content, Stream source, ILogger? logger)
        {
            var metadata = new MediaMetadata(content.Seconds, content.Width, content.Height, content.IsAnimated);
            try
            {
                switch (content.Kind)
                {
                    case NewsletterMediaKind.Audio or NewsletterMediaKind.Ptt when content.Seconds == null:
                        if (await MediaMessageUtil.GetAudioDuration(AudioDurationUtil.StreamSource(source)).ConfigureAwait(false) is { } duration)
                        {
                            metadata = metadata with { Seconds = (uint)duration };
                        }
                        break;
                    case NewsletterMediaKind.Video or NewsletterMediaKind.Gif when content.Seconds == null || content.Width == null || content.Height == null:
                        if (await MediaMessageUtil.GetVideoMetadata(AudioDurationUtil.StreamSource(source)).ConfigureAwait(false) is { } video)
                        {
                            metadata = metadata with { Seconds = content.Seconds ?? video.Seconds };
                            // the caller's dimensions stay together rather than mixing with the file's
                            if (content.Width == null && content.Height == null)
                            {
                                metadata = metadata with { Width = video.Width, Height = video.Height };
                            }
                        }
                        break;
                    case NewsletterMediaKind.Sticker when content.IsAnimated == null:
                        var header = new byte[21];
                        source.Position = 0;
                        var read = 0;
                        while (read < header.Length)
                        {
                            var n = await source.ReadAsync(header.AsMemory(read)).ConfigureAwait(false);
                            if (n == 0) break;
                            read += n;
                        }
                        metadata = metadata with { IsAnimated = MediaMessageUtil.IsAnimatedWebp(header.AsSpan(0, read)) };
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.Warn(new { ex.Message }, "failed to obtain extra info");
            }

            return metadata;
        }

        private static Message Build(NewsletterMediaMessage content, MediaUploadResult uploaded, byte[] sha, ulong length, MediaMetadata metadata)
        {
            // channel previews load the server-generated thumbnail of an image or video (WAWebGenerateImageMessageProto, #3069)
            var serverThumb = uploaded.ThumbnailInfo is { ThumbnailDirectPath.Length: > 0, ThumbnailSha256.Length: > 0 } info ? info : null;
            var mimetype = string.IsNullOrEmpty(content.Mimetype) ? DefaultMimetype(content.Kind) : content.Mimetype;
            var fileSha = ByteString.CopyFrom(sha);
            var thumbnail = content.JpegThumbnail is { Length: > 0 } ? ByteString.CopyFrom(content.JpegThumbnail) : null;
            var m = new Message();
            object payload;
            switch (content.Kind)
            {
                case NewsletterMediaKind.Image:
                    var image = new Message.Types.ImageMessage { Url = uploaded.Url ?? "", DirectPath = uploaded.DirectPath ?? "", FileSha256 = fileSha, FileLength = length, Mimetype = mimetype };
                    if (!string.IsNullOrEmpty(content.Caption)) image.Caption = content.Caption;
                    if (content.Width is { } w) image.Width = w;
                    if (content.Height is { } h) image.Height = h;
                    if (serverThumb != null)
                    {
                        image.ThumbnailDirectPath = serverThumb.ThumbnailDirectPath;
                        image.ThumbnailSha256 = ByteString.FromBase64(serverThumb.ThumbnailSha256);
                    }
                    if (thumbnail != null) image.JpegThumbnail = thumbnail;
                    if (content.ContextInfo != null) image.ContextInfo = content.ContextInfo;
                    m.ImageMessage = image;
                    payload = image;
                    break;
                case NewsletterMediaKind.Video or NewsletterMediaKind.Gif or NewsletterMediaKind.Ptv:
                    var video = new Message.Types.VideoMessage { Url = uploaded.Url ?? "", DirectPath = uploaded.DirectPath ?? "", FileSha256 = fileSha, FileLength = length, Mimetype = mimetype };
                    if (content.Kind == NewsletterMediaKind.Gif) video.GifPlayback = true;
                    if (!string.IsNullOrEmpty(content.Caption)) video.Caption = content.Caption;
                    if (metadata.Seconds is { } secs) video.Seconds = secs;
                    if (metadata.Width is { } vw) video.Width = vw;
                    if (metadata.Height is { } vh) video.Height = vh;
                    if (serverThumb != null && content.Kind == NewsletterMediaKind.Video)
                    {
                        video.ThumbnailDirectPath = serverThumb.ThumbnailDirectPath;
                        video.ThumbnailSha256 = ByteString.FromBase64(serverThumb.ThumbnailSha256);
                    }
                    if (thumbnail != null) video.JpegThumbnail = thumbnail;
                    if (content.ContextInfo != null) video.ContextInfo = content.ContextInfo;
                    // Baileys: obj.ptvMessage = obj.videoMessage
                    if (content.Kind == NewsletterMediaKind.Ptv) m.PtvMessage = video; else m.VideoMessage = video;
                    payload = video;
                    break;
                case NewsletterMediaKind.Audio or NewsletterMediaKind.Ptt:
                    var audio = new Message.Types.AudioMessage { Url = uploaded.Url ?? "", DirectPath = uploaded.DirectPath ?? "", FileSha256 = fileSha, FileLength = length, Mimetype = mimetype };
                    if (content.Kind == NewsletterMediaKind.Ptt) audio.Ptt = true;
                    if (metadata.Seconds is { } s) audio.Seconds = s;
                    if (content.ContextInfo != null) audio.ContextInfo = content.ContextInfo;
                    m.AudioMessage = audio;
                    payload = audio;
                    break;
                case NewsletterMediaKind.Sticker:
                    var sticker = new Message.Types.StickerMessage { Url = uploaded.Url ?? "", DirectPath = uploaded.DirectPath ?? "", FileSha256 = fileSha, FileLength = length, Mimetype = mimetype, StickerSentTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                    if (content.Width is { } sw) sticker.Width = sw;
                    if (content.Height is { } sh) sticker.Height = sh;
                    if (metadata.IsAnimated is { } animated) sticker.IsAnimated = animated;
                    if (content.ContextInfo != null) sticker.ContextInfo = content.ContextInfo;
                    m.StickerMessage = sticker;
                    payload = sticker;
                    break;
                default:
                    var doc = new Message.Types.DocumentMessage { Url = uploaded.Url ?? "", DirectPath = uploaded.DirectPath ?? "", FileSha256 = fileSha, FileLength = length, Mimetype = mimetype, FileName = string.IsNullOrEmpty(content.FileName) ? "file" : content.FileName };
                    if (!string.IsNullOrEmpty(content.Caption)) doc.Caption = content.Caption;
                    if (thumbnail != null) doc.JpegThumbnail = thumbnail;
                    if (content.ContextInfo != null) doc.ContextInfo = content.ContextInfo;
                    m.DocumentMessage = doc;
                    payload = doc;
                    break;
            }

            if (!string.IsNullOrEmpty(uploaded.Handle))
            {
                NewsletterMediaHandles.Register(payload, uploaded.Handle);
            }

            return m;
        }

        /// <summary>Baileys <c>generateWAMessageContent</c> poll branch: the single select poll is <c>pollCreationMessageV3</c>, the multiple choice one <c>pollCreationMessage</c>.</summary>
        public static Message BuildPoll(NewsletterPollMessage poll)
        {
            if (string.IsNullOrEmpty(poll.Name) || poll.Values.Count == 0)
            {
                throw new Boom("A poll needs a name and options", new BoomData(400));
            }

            // the content type is always sent for a channel poll (WA Web); the option hashes of an image poll are checked like any other poll
            return PollMessageUtil.BuildPoll(poll.Name, poll.Values, (int)poll.SelectableCount,
                poll.ContentType == NewsletterPollContentType.Image ? PollMessageContentType.Image : PollMessageContentType.Text,
                poll.OptionImageHashes, null, false);
        }

        private static readonly Dictionary<MessageAssociation.Types.AssociationType, string> WireAssociationTypes = new()
        {
            [MessageAssociation.Types.AssociationType.MediaPoll] = "media_poll",
            [MessageAssociation.Types.AssociationType.HdImageDualUpload] = "hd_image_dual_upload",
            [MessageAssociation.Types.AssociationType.HdVideoDualUpload] = "hd_video_dual_upload",
            [MessageAssociation.Types.AssociationType.HevcVideoDualUpload] = "hevc_video_dual_upload",
        };

        private static Message.Types.PollCreationMessage? PollCreation(Message m)
            => m.PollCreationMessage ?? m.PollCreationMessageV2 ?? m.PollCreationMessageV3 ?? m.PollCreationMessageV5 ?? m.PollCreationMessageV6;

        private static bool IsPollResult(Message m) => m.PollResultSnapshotMessage != null || m.PollResultSnapshotMessageV3 != null;

        /// <summary>
        /// The channel <c>&lt;message&gt;</c> stanza of the relay (Baileys <c>relayMessage</c> newsletter branch): <c>&lt;meta&gt;</c> (poll type, content type,
        /// <c>is_wamo_sub</c>) when needed and the <c>&lt;plaintext&gt;</c> node with the unencrypted message (none for a delete). <paramref name="mediaType"/>
        /// is the media type of <paramref name="patched"/> (null when it has none); <paramref name="handle"/> the upload handle of a media post.
        /// </summary>
        public static BinaryNode BuildStanza(string jid, string messageId, Message patched, NewsletterMutation mutation, bool subscriberOnly, string? mediaType, string? handle, IReadOnlyDictionary<string, string>? additionalAttributes, string? messageType = null)
        {
            var normalized = MessageUtil.NormalizeMessageContent(patched) ?? patched;
            var isMedia = IsNewsletterMediaType(mediaType);
            var pollCreation = PollCreation(normalized);
            var isPollResult = IsPollResult(normalized);
            var isMutation = mutation != NewsletterMutation.None;

            var type = isMedia
                ? "media"
                : isMutation
                    ? "text"
                    : pollCreation != null || isPollResult
                        ? "poll"
                        : messageType ?? "text";

            // WA Web merges every meta attribute into one <meta> child
            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!isMutation && pollCreation != null)
            {
                meta["polltype"] = "creation";
                meta["contenttype"] = pollCreation.PollContentType == Message.Types.PollContentType.Image ? "image" : "text";
            }
            else if (!isMutation && isPollResult)
            {
                meta["polltype"] = "result_snapshot";
            }

            // the channel delivery schema defines the HD values; WA Web currently publishes this attribute for media polls
            if (!isMutation && isMedia && patched.MessageContextInfo?.MessageAssociation is { HasAssociationType: true } association
                && WireAssociationTypes.TryGetValue(association.AssociationType, out var wireAssociation))
            {
                meta["message_association_type"] = wireAssociation;
            }

            if (subscriberOnly && (type == "text" || isMedia || pollCreation != null || isPollResult))
            {
                meta["is_wamo_sub"] = "true";
            }

            var content = new List<BinaryNode>();
            if (meta.Count > 0)
            {
                var metaNode = new BinaryNode("meta");
                foreach (var (key, value) in meta) metaNode.attrs[key] = value;
                content.Add(metaNode);
            }

            var plaintext = new BinaryNode("plaintext");
            if (isMedia)
            {
                plaintext.attrs["mediatype"] = mediaType!;
            }
            if (mutation != NewsletterMutation.Revoke)
            {
                plaintext.content = patched.ToByteArray();
            }
            content.Add(plaintext);

            var stanza = new BinaryNode("message");
            stanza.attrs["to"] = jid;
            stanza.attrs["id"] = messageId;
            stanza.attrs["type"] = type;
            if (!isMutation && isMedia && !string.IsNullOrEmpty(handle))
            {
                stanza.attrs["media_id"] = handle;
            }
            if (isMutation)
            {
                stanza.attrs["edit"] = mutation == NewsletterMutation.Edit ? "3" : "8";
            }
            if (additionalAttributes != null)
            {
                foreach (var (key, value) in additionalAttributes) stanza.attrs[key] = value;
            }
            stanza.content = content.ToArray();
            return stanza;
        }
    }
}
