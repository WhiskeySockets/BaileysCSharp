using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Interactive;
using BaileysCSharp.Core.Types.Sending.Interfaces;
using BaileysCSharp.Core.Types.Sending.Media;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using BaileysCSharp.Core.Utils.Extensions;
using Proto;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.JidUtils;
using static BaileysCSharp.Core.Utils.MediaMessageUtil;
using static Proto.Message.Types;

namespace BaileysCSharp.Core.Utils
{
    public class MessageUtil
    {
        public static Message NormalizeMessageContent(Message? content)
        {
            if (content == null)
                return null;

            // set max iterations to prevent an infinite loop
            for (var i = 0; i < 5; i++)
            {
                var inner = GetFutureProofMessage(content);

                if (inner == null)
                {
                    break;

                }

                content = inner.Message;
                if (content == null)
                {
                    break;
                }
            }
            return content;
        }



        public static FutureProofMessage? GetFutureProofMessage(Message content)
        {
            return content.EphemeralMessage ??
              content.ViewOnceMessage ??
              content.DocumentWithCaptionMessage ??
              content.ViewOnceMessageV2 ??
              content.ViewOnceMessageV2Extension ??
              content.EditedMessage ??
              content.AssociatedChildMessage ??
              content.PollCreationOptionImageMessage ??
              content.GroupStatusMessage ??
              content.GroupStatusMessageV2 ??
              // sound stickers: a stickerMessage carrying an audioMessage, wrapped so older clients skip it (#3064)
              content.AudioStickerMessage;
        }

        public static PropertyInfo? GetContentType(Message content)
        {
            if (content == null)
            {
                return null;
            }
            // the image of a poll option is a wrapped child: its content type is the child's
            if (content.PollCreationOptionImageMessage != null)
            {
                content = NormalizeMessageContent(content);
            }
            if (content == null)
            {
                return null;
            }
            if (content.SenderKeyDistributionMessage != null)
                return null;

            var type = content.GetType();
            var keys = type.GetProperties().Where(x => (x.Name == "Conversation" || (x.Name.Contains("Message")))).ToArray();
            foreach (var key in keys)
            {
                if (key.PropertyType == typeof(bool))
                {
                    continue;
                }

                var value = key.GetValue(content, null);
                if (value != null && value?.ToString() != "")
                {
                    var propertyName = key.Name.Replace("Has", "");
                    var property = type.GetProperty(propertyName);
                    return property;
                }
            }
            return null;
        }


        public static WebMessageInfo GenerateWAMessageFromContent(string jid, Message message, IMessageGenerationOptionsFromContent? options = null)
        {
            var webmessage = new WebMessageInfo();
            if (options?.Quoted != null)
            {
                var quoted = options.Quoted;
                var participant = "";
                if (quoted.Key.FromMe)
                {
                    participant = options.UserJid;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(quoted.Participant))
                    {
                        participant = quoted.Participant;
                    }
                    else if (!string.IsNullOrWhiteSpace(quoted.Key.Participant))
                    {
                        participant = quoted.Key.Participant;
                    }
                    else
                    {
                        participant = quoted.Key.RemoteJid;
                    }
                }

                var quotedMsg = NormalizeMessageContent(quoted.Message);
                var contentType = GetContentType(quotedMsg);
                if (contentType != null)
                {
                    var valueToKeep = contentType.GetValue(quotedMsg, null);
                    quotedMsg = new Message();
                    contentType.SetValue(quotedMsg, valueToKeep);
                }
                var contextInfo = new ContextInfo()
                {
                    Participant = JidNormalizedUser(participant),
                    StanzaId = quoted.Key.Id,
                    QuotedMessage = quotedMsg,
                };
                // WAWebMsgModel.msgContextInfo only sets remoteJid when the quote comes from another chat (a group or status quoted in a
                // private reply). A device suffix or the LID/PN alias of the same 1:1 chat is not another chat, and mobile clients drop the
                // quote when it is set (#3091).
                var quotedChat = quoted.Key.RemoteJid;
                var isSameChat = new[] { quotedChat, quoted.Key.RemoteJidAlt }
                    .Any(chat => !string.IsNullOrEmpty(chat) && JidNormalizedUser(chat) == JidNormalizedUser(jid));
                if (!string.IsNullOrEmpty(quotedChat) && !isSameChat)
                {
                    contextInfo.RemoteJid = quotedChat;
                }
                // upstream sets it on the inner message, so a view once wrapper does not hide it
                (NormalizeMessageContent(message) ?? message).SetContextInfo(contextInfo);
            }

            // an already wrapped post (e.g. a stored one being regenerated) is still a post, not an addon
            var isGroupStatusPost = options?.GroupStatus == true && (GroupStatusUtil.HasGroupStatusWrapper(message) || !GroupStatusUtil.IsGroupStatusAddon(message));
            if (options?.GroupStatus == true)
            {
                if (!IsJidGroup(jid))
                {
                    throw new Boom("Group statuses can only be sent to a group", new BoomData(400));
                }

                message = GroupStatusUtil.WrapGroupStatusMessage(message);
            }

            webmessage.Key = new MessageKey()
            {
                FromMe = true,
                Id = options?.MessageID ?? GenerateMessageID(),
                RemoteJid = jid,
            };
            webmessage.Message = message;
            webmessage.MessageTimestamp = (ulong)(DateTimeOffset.Now.ToUnixTimeSeconds());
            webmessage.Status = WebMessageInfo.Types.Status.Pending;
            if (isGroupStatusPost)
            {
                webmessage.IsGroupStatus = true;
            }

            return webmessage;
        }

        public static async Task<WebMessageInfo> GenerateWAMessage(string jid, IAnyMessageContent content, IMessageGenerationOptions? options = null)
        {
            return GenerateWAMessageFromContent(jid,
                await GenerateWAMessageContent(content, options),
                options);
        }

        /// <summary>Baileys <c>generateWAMessageContent</c> (text branch): copies a link preview onto an extended text message.</summary>
        internal static void ApplyUrlInfo(ExtendedTextMessage ext, WAUrlInfo? urlInfo)
        {
            if (urlInfo == null)
            {
                return;
            }

            ext.MatchedText = urlInfo.MatchedText ?? "";
            if (urlInfo.JpegThumbnail != null)
            {
                ext.JpegThumbnail = Google.Protobuf.ByteString.CopyFrom(urlInfo.JpegThumbnail);
            }
            ext.Description = urlInfo.Description ?? "";
            ext.Title = urlInfo.Title ?? "";
            ext.PreviewType = ExtendedTextMessage.Types.PreviewType.None;

            var img = urlInfo.HighQualityThumbnail;
            if (img != null)
            {
                ext.ThumbnailDirectPath = img.DirectPath;
                ext.MediaKey = img.MediaKey;
                ext.MediaKeyTimestamp = img.MediaKeyTimestamp;
                ext.ThumbnailWidth = img.Width;
                ext.ThumbnailHeight = img.Height;
                ext.ThumbnailSha256 = img.FileSha256;
                ext.ThumbnailEncSha256 = img.FileEncSha256;
            }
        }

        public static async Task<Message> GenerateWAMessageContent<T>(T message, IMessageContentGenerationOptions? options = null) where T : IAnyMessageContent
        {
            var m = new Message();

            // interactive content: contextInfo and mentions go on the inner message, before a view once wrapper
            var interactiveHandled = false;
            if (message is InteractiveMessageContent or ReplyButtonsMessageContent or TemplateMessageContent or ListMessageContent
                or NativeFlowResponseMessageContent or ButtonReplyMessageContent)
            {
                interactiveHandled = true;
                var prepareMedia = new InteractiveMessageUtil.InteractiveMediaPreparer(media => PrepareWAMessageMedia(media, options));
                ContextInfo? contentContext = null;
                switch (message)
                {
                    case InteractiveMessageContent interactive:
                        contentContext = interactive.ContextInfo;
                        m.InteractiveMessage = await InteractiveMessageUtil.BuildInteractiveMessage(interactive.Interactive, prepareMedia, options?.Logger).ConfigureAwait(false);
                        break;
                    case ReplyButtonsMessageContent replyButtons:
                        contentContext = replyButtons.ContextInfo;
                        m.ButtonsMessage = await InteractiveMessageUtil.BuildButtonsMessage(replyButtons.ReplyButtons, prepareMedia).ConfigureAwait(false);
                        break;
                    case TemplateMessageContent template:
                        contentContext = template.ContextInfo;
                        m.TemplateMessage = await InteractiveMessageUtil.BuildTemplateMessage(template.Template, prepareMedia).ConfigureAwait(false);
                        break;
                    case ListMessageContent list:
                        contentContext = list.ContextInfo;
                        m.ListMessage = InteractiveMessageUtil.BuildListMessage(list.List);
                        break;
                    case NativeFlowResponseMessageContent response:
                        contentContext = response.ContextInfo;
                        m.InteractiveResponseMessage = InteractiveMessageUtil.BuildNativeFlowResponse(response.NativeFlowResponse);
                        break;
                    case ButtonReplyMessageContent reply:
                        if (reply.Type == ButtonReplyType.Template)
                        {
                            var templateReply = new TemplateButtonReplyMessage
                            {
                                SelectedDisplayText = reply.ButtonReply.DisplayText,
                                SelectedId = reply.ButtonReply.Id,
                                SelectedIndex = reply.ButtonReply.Index,
                            };
                            if (reply.ButtonReply.CarouselCardIndex != null) templateReply.SelectedCarouselCardIndex = reply.ButtonReply.CarouselCardIndex.Value;
                            m.TemplateButtonReplyMessage = templateReply;
                        }
                        else
                        {
                            m.ButtonsResponseMessage = new ButtonsResponseMessage
                            {
                                SelectedButtonId = reply.ButtonReply.Id,
                                SelectedDisplayText = reply.ButtonReply.DisplayText,
                                Type = ButtonsResponseMessage.Types.Type.DisplayText,
                            };
                        }
                        break;
                }

                ApplyInteractiveContext(m, message as IMentionable, contentContext);
            }
            else if (message is TextMessageContent text)
            {
                var extContent = new ExtendedTextMessage()
                {
                    Text = text.Text,
                };

                // Baileys: an explicit linkPreview wins, otherwise one is generated from the first URL of the text
                var urlInfo = text.LinkPreview;
                if (urlInfo == null && !text.DisableLinkPreview)
                {
                    urlInfo = await LinkPreviewUtil.GenerateLinkPreviewIfRequired(text.Text, options?.GetUrlInfo, options?.Logger).ConfigureAwait(false);
                }
                ApplyUrlInfo(extContent, urlInfo);

                m.ExtendedTextMessage = extContent;
                ///TODO generateLinkPreviewIfRequired
            }
            else if (message is ContactMessageContent contact)
            {
                m.ContactMessage = new ContactMessage()
                {
                    DisplayName = contact.Contact.FullName,
                    Vcard = $"BEGIN:VCARD\nVERSION:3.0\nFN:{contact.Contact.FullName}\nORG:;\nTEL;type=CELL;type=VOICE;waid={contact.Contact.ContactNumber}:+{contact.Contact.ContactNumber}\nEND:VCARD"
                };
            }
            else if (message is LocationMessageContent location)
            {
                m.LocationMessage = location.Location;
            }
            else if (message is ReactMessageContent reaction)
            {
                m.ReactionMessage = new ReactionMessage()
                {
                    SenderTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Key = reaction.Key,
                    Text = reaction.ReactText
                };
            }

            //delete
            //forward
            //disappearingMessagesInChat
            //buttonReply
            //product
            //listReply
            //requestPhoneNumber

            else if (message is PollMessageContent poll)
            {
                m = PollMessageUtil.BuildPoll(poll.Name, poll.Values, poll.SelectableCount, poll.ContentType, poll.OptionImageHashes, poll.MessageSecret, poll.ToAnnouncementGroup);
            }
            else if (message is AnyMediaMessageContent media)
            {
                m = await PrepareWAMessageMedia(media, options);
            }


            //Buttons

            //Sections

            if (message is IViewOnce viewOnce && viewOnce.ViewOnce)
            {
                m = new Message()
                {
                    ViewOnceMessage = new FutureProofMessage { Message = m }
                };
            }

            // Works
            if (!interactiveHandled && message is IMentionable mentionable && mentionable.Mentions?.Length > 0)
            {
                var contentType = GetContentType(m);
                if (contentType != null)
                {
                    var contextInfo = new ContextInfo();
                    contextInfo.MentionedJid.AddRange(mentionable.Mentions);
                    m.SetContextInfo(contextInfo);
                }
            }

#pragma warning disable CS0618 // legacy IButtonable path, superseded by ReplyButtonsMessageContent
            if (message is IButtonable buttonable && buttonable.Buttons?.Length > 0)
            {
                var buttonsMessage = new ButtonsMessage()
                {
                    
                };
                foreach (var item in buttonable.Buttons)
                {
                    buttonsMessage.Buttons.Add(item);
                }

                if (message is TextMessageContent textmessage)
                {
                    buttonsMessage.ContentText = textmessage.Text;
                    buttonsMessage.HeaderType = ButtonsMessage.Types.HeaderType.Empty;
                }
                m = new Message()
                {
                    ButtonsMessage = buttonsMessage
                };
            }
#pragma warning restore CS0618

            // Baileys: the key of the parent album message (deprecated upstream in favour of association MEDIA_ALBUM)
            if (message is IAssociable { AlbumParentKey: { } albumParentKey })
            {
                m.MessageContextInfo ??= new MessageContextInfo();
                m.MessageContextInfo.MessageAssociation = new MessageAssociation
                {
                    AssociationType = MessageAssociation.Types.AssociationType.MediaAlbum,
                    ParentMessageKey = albumParentKey,
                };
            }

            // Baileys: every message that carries a reporting token gets a random 32 byte message secret
            if (ReportingUtils.ShouldIncludeReportingToken(m))
            {
                m.MessageContextInfo ??= new MessageContextInfo();
                if (m.MessageContextInfo.MessageSecret.IsEmpty)
                {
                    m.MessageContextInfo.MessageSecret = Google.Protobuf.ByteString.CopyFrom(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                }
            }

            return m;
        }


        public static Dictionary<string, string> MEDIA_KEYS = new Dictionary<string, string>
        {
            {typeof(ImageMessageContent).Name, "Image" },
            {typeof(AudioMessageContent).Name, "Audio" },
            {typeof(VideoMessageContent).Name, "Video" },
            {typeof(DocumentMessageContent).Name,"Document" }
        };

        /// <summary>Baileys: mentions replace <c>mentionedJid</c>, then the content's contextInfo is merged over the message's own.</summary>
        private static void ApplyInteractiveContext(Message m, IMentionable? mentionable, ContextInfo? contextInfo)
        {
            var target = (IContextable?)m.InteractiveMessage ?? (IContextable?)m.ButtonsMessage ?? (IContextable?)m.TemplateMessage
                ?? (IContextable?)m.ListMessage ?? (IContextable?)m.InteractiveResponseMessage;
            if (target == null)
            {
                return;
            }

            if (mentionable?.Mentions is { Length: > 0 } mentions)
            {
                target.ContextInfo ??= new ContextInfo();
                target.ContextInfo.MentionedJid.Clear();
                target.ContextInfo.MentionedJid.AddRange(mentions);
            }

            if (contextInfo != null)
            {
                if (target.ContextInfo == null)
                {
                    target.ContextInfo = contextInfo;
                }
                else
                {
                    target.ContextInfo.MergeFrom(contextInfo);
                }
            }
        }

        internal static async Task<Message> PrepareWAMessageMedia<T>(T message, IMediaGenerationOptions? options) where T : AnyMediaMessageContent
        {
            var key = message.GetType().Name;
            if (!MEDIA_KEYS.TryGetValue(key, out string? mediaType))
            {
                mediaType = null;
            }

            // /mms/video
            // /mms/document
            // /mms/audio
            // /mms/image
            // /product/image
            // /mms/md-app-state

            if (string.IsNullOrEmpty(mediaType))
                throw new Boom("Invalid media type", new BoomData(400));

            var uploadData = new MediaUploadData();
            uploadData.CopyMatchingValues(message);


            var mediaData = message.FindMatchingValue<T, Stream>(mediaType);
            if (mediaData == null)
                throw new Boom("Invalid media type", new BoomData(400));

            uploadData.Media = mediaData;


            // check if cacheable + generate cache key
            if (mediaType == "document" && string.IsNullOrEmpty(uploadData.FileName))
            {
                uploadData.FileName = "file";
            }

            // check for cache hit
            ///TODO:
            ///

            var requiresDurationComputation = mediaType == "Audio" && uploadData.Seconds == 0;
            var requiresThumbnailComputation = (mediaType == "Image" || mediaType == "Video") && uploadData.JpegThumbnail == null;

            // duration and display size of a video, read from the MP4 when the caller left any of them out (the thumbnail step reads them too)
            var requiresVideoMetadata = mediaType == "Video" && (uploadData.Seconds == 0 || uploadData.Width == 0 || uploadData.Height == 0);

            var requiresWaveformProcessing = mediaType == "Audio" && uploadData.Ptt;
            var requiresAudioBackground = options?.BackgroundColor != null && mediaType == "Audio" && uploadData.Ptt;
            var requiresOriginalForSomeProcessing = requiresDurationComputation || requiresThumbnailComputation;

            await using var result = await EncryptedStreamAsync(uploadData.Media, mediaType).ConfigureAwait(false);

            // url safe Base64 encode the SHA256 hash of the body

            var uploaded = await options.Upload(result.EncWriteStream, new MediaUploadOptions()
            {
                FileEncSha256B64 = result.FileEncSha256.ToBase64(),
                MediaType = mediaType,
                TimeOutMs = options.MediaUploadTimeoutMs
            });

            if (requiresDurationComputation || (requiresVideoMetadata && !requiresThumbnailComputation))
            {
                await message.Process();
            }
            if (requiresThumbnailComputation)
            {
                await message.Process();
                if (message is VideoMessageContent video)
                {
                    var thumnailUpload = video.ExtractThumbnail();
                    await using var thumnailResult = await EncryptedStreamAsync(thumnailUpload.Media, "thumbnail-link").ConfigureAwait(false);
                    var thumbnail = await options.Upload(thumnailResult.EncWriteStream, new MediaUploadOptions()
                    {
                        FileEncSha256B64 = thumnailResult.FileEncSha256.ToBase64(),
                        MediaType = "thumbnail-link",
                        TimeOutMs = options.MediaUploadTimeoutMs
                    });
                    video.SetThumbnail(thumbnail, thumnailResult);

                }
            }

            if (requiresWaveformProcessing)
            {

            }

            IMediaMessage? media = message.ToMediaMessage();
            media.CopyMatchingValues(result);
            media.CopyMatchingValues(uploaded);


            //Set Values

            var m = new Message()
            {

            };
            if (media != null)
            {
                m.SetMediaMessage(media, message.Property);
            }
            return m;
        }


        public static void Append(HMACSHA256 hmac, byte[] buffer, bool isFinal)
        {
            if (!isFinal)
            {
                hmac.TransformBlock(buffer, 0, buffer.Length, buffer, 0);
            }
            else
            {
                hmac.TransformFinalBlock(buffer, 0, buffer.Length);
            }
        }

    }
}
