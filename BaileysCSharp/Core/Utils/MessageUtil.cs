using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending;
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
              content.EditedMessage;
        }

        public static PropertyInfo? GetContentType(Message content)
        {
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
                // if a participant is quoted, then it must be a group
                // hence, remoteJid of group must also be entered
                if (jid != quoted?.Key?.RemoteJid)
                {
                    contextInfo.RemoteJid = quoted.Key.RemoteJid;
                }
                message.SetContextInfo(contextInfo);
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

            if (message is TextMessageContent text)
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
            //poll
            //requestPhoneNumber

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
                    ViewOnceMessage =
                    {
                        Message = m
                    }
                };
            }

            // Works
            if (message is IMentionable mentionable && mentionable.Mentions?.Length > 0)
            {
                var contentType = GetContentType(m);
                if (contentType != null)
                {
                    var contextInfo = new ContextInfo();
                    contextInfo.MentionedJid.AddRange(mentionable.Mentions);
                    m.SetContextInfo(contextInfo);
                }
            }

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

        private static async Task<Message> PrepareWAMessageMedia<T>(T message, IMediaGenerationOptions? options) where T : AnyMediaMessageContent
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

            if (requiresDurationComputation)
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
