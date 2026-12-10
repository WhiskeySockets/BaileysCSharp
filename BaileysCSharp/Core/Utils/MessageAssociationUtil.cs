using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.Interfaces;
using BaileysCSharp.Core.Types.Sending.Media;
using Proto;
using static BaileysCSharp.Core.Utils.JidUtils;
using AssociationType = Proto.MessageAssociation.Types.AssociationType;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>The association a send resolved to: the type and the key of the parent message.</summary>
    public sealed record ResolvedAssociation(AssociationType Type, MessageKey ParentKey, bool IsAlbumParentKey);

    /// <summary>Baileys <c>sendMessage</c> association checks and <c>associateMessage</c>: links a message to a previously sent one.</summary>
    public static class MessageAssociationUtil
    {
        /// <summary>The facts about the content that the association checks look at.</summary>
        private readonly record struct ContentFacts(bool IsImage, bool IsVideo, bool IsEdit, bool ViewOnce, bool IsPtvOrGif);

        private static ContentFacts FactsOf(IAnyMessageContent content) => new(
            IsImage: content is ImageMessageContent,
            IsVideo: content is VideoMessageContent,
            IsEdit: content is IEditable { Edit: not null },
            ViewOnce: content is IViewOnce { ViewOnce: true },
            IsPtvOrGif: content is VideoMessageContent { GifPlayback: true });

        /// <summary>
        /// Resolves and validates the association of a send (Baileys <c>sendMessage</c>): both <c>association</c> and <c>albumParentKey</c> throw
        /// "Use either association or albumParentKey"; the type must be a known name (or <c>HD</c>) and fit the content (<c>MEDIA_POLL</c> and the image
        /// copies need an image, the video copies a video; HD copies need a regular image or video, no edit, view once, broadcast, round video or gif).
        /// Returns null when the content has no association.
        /// </summary>
        public static ResolvedAssociation? Resolve(IAnyMessageContent content, string jid)
            => content is IAssociable associable ? Resolve(associable, FactsOf(content), jid) : null;

        /// <summary>The same checks for channel media.</summary>
        public static ResolvedAssociation? ResolveNewsletter(NewsletterMediaMessage media, string jid)
            => Resolve(media, new ContentFacts(
                IsImage: media.Kind == NewsletterMediaKind.Image,
                IsVideo: media.Kind is NewsletterMediaKind.Video or NewsletterMediaKind.Ptv or NewsletterMediaKind.Gif,
                IsEdit: false,
                ViewOnce: false,
                IsPtvOrGif: media.Kind is NewsletterMediaKind.Ptv or NewsletterMediaKind.Gif), jid);

        private static ResolvedAssociation? Resolve(IAssociable content, ContentFacts facts, string jid)
        {
            var association = content.Association;
            var albumParentKey = content.AlbumParentKey;
            if (association != null && albumParentKey != null)
            {
                throw new Boom("Use either association or albumParentKey", new BoomData(400));
            }

            if (association == null)
            {
                return albumParentKey == null ? null : new ResolvedAssociation(AssociationType.MediaAlbum, albumParentKey, true);
            }

            var type = association.Type ?? "";
            var expectedContent =
                type == MessageAssociationTypes.Hd
                    ? !facts.IsImage && !facts.IsVideo ? "image or video" : null
                    : type.EndsWith("_VIDEO_DUAL_UPLOAD", StringComparison.Ordinal)
                        ? !facts.IsVideo ? "video" : null
                        : (type == MessageAssociationTypes.MediaPoll || type.EndsWith("_IMAGE_DUAL_UPLOAD", StringComparison.Ordinal)) && !facts.IsImage ? "image" : null;
            if (expectedContent != null)
            {
                throw new Boom($"Association type {type} requires {expectedContent} content", new BoomData(400));
            }

            var name = type == MessageAssociationTypes.Hd
                ? facts.IsImage ? MessageAssociationTypes.HdImageDualUpload : MessageAssociationTypes.HdVideoDualUpload
                : type;
            if (!MessageAssociationTypes.TryGet(name, out var associationType))
            {
                throw new Boom($"Unknown association type {type}", new BoomData(400));
            }

            if (associationType is AssociationType.HdImageDualUpload or AssociationType.HdVideoDualUpload or AssociationType.HevcVideoDualUpload
                && (facts.IsEdit || facts.ViewOnce || IsBroadcast(jid) || (facts.IsVideo && facts.IsPtvOrGif)))
            {
                throw new Boom($"Association type {type} requires a regular {(facts.IsImage ? "image" : "video")}", new BoomData(400));
            }

            if (association.Parent == null)
            {
                throw new Boom($"Association type {type} requires the key of the parent message", new BoomData(400));
            }

            return new ResolvedAssociation(associationType, association.Parent, false);
        }

        /// <summary>Whether a child must wait for the ack of its parent: not an album child, and a parent that is ours (<c>fromMe</c> is not false).</summary>
        public static bool WaitsForParentAck(ResolvedAssociation association)
            => !association.IsAlbumParentKey
               && association.Type != AssociationType.MediaAlbum
               && !string.IsNullOrEmpty(association.ParentKey.Id)
               && (!association.ParentKey.HasFromMe || association.ParentKey.FromMe);

        /// <summary>
        /// Baileys <c>associateMessage</c>: writes the association into the message context. An image poll option is wrapped in
        /// <c>pollCreationOptionImageMessage</c> and an HD image copy in <c>associatedChildMessage</c> (so clients that do not know the association
        /// skip the child); other children carry the association in their own <c>messageContextInfo</c>. Legacy album associations stay on the outer
        /// message, including for edits.
        /// </summary>
        public static void Associate(WebMessageInfo message, AssociationType associationType, MessageKey parentKey, bool isNewsletterMutation, string jid)
        {
            var edit = message.Message?.ProtocolMessage;
            var attachToEdit = associationType != AssociationType.MediaAlbum
                && (isNewsletterMutation || (associationType == AssociationType.MediaPoll && edit?.EditedMessage != null));
            var child = attachToEdit ? edit?.EditedMessage : message.Message;
            if (child == null) return;

            // the payload objects stay the same (a channel upload handle is registered by them); only the context moves to the wrapper
            var payload = child;
            var childContext = payload.MessageContextInfo ?? new MessageContextInfo();
            payload.MessageContextInfo = null;
            childContext.MessageAssociation = new MessageAssociation { AssociationType = associationType, ParentMessageKey = parentKey };

            if (associationType == AssociationType.MediaPoll)
            {
                var wrapped = new Message
                {
                    PollCreationOptionImageMessage = new Message.Types.FutureProofMessage { Message = payload },
                    MessageContextInfo = childContext,
                };
                if (attachToEdit && edit != null)
                {
                    edit.EditedMessage = wrapped;
                }
                else
                {
                    message.Message = wrapped;
                }
            }
            else if (associationType == AssociationType.HdImageDualUpload && !IsJidNewsletter(jid))
            {
                // WA Web wraps HD images so clients that do not recognize the association skip the child
                message.Message = new Message
                {
                    AssociatedChildMessage = new Message.Types.FutureProofMessage { Message = payload },
                    MessageContextInfo = childContext,
                };
            }
            else
            {
                payload.MessageContextInfo = childContext;
            }
        }
    }
}
