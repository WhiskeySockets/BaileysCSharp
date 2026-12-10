using Proto;
using AssociationType = Proto.MessageAssociation.Types.AssociationType;

namespace BaileysCSharp.Core.Types
{
    /// <summary>
    /// Baileys <c>messageAssociationTypes</c>: the WhatsApp association names (<c>MEDIA_ALBUM</c>, <c>MEDIA_POLL</c>, <c>HD_IMAGE_DUAL_UPLOAD</c>, ...)
    /// and their protobuf values. <see cref="Hd"/> is the shortcut Baileys accepts for an HD image or video copy. Pass-through types are
    /// written as given and the receiving client decides how to handle them.
    /// </summary>
    public static class MessageAssociationTypes
    {
        /// <summary>The shortcut for an HD copy: <c>HD_IMAGE_DUAL_UPLOAD</c> for an image, <c>HD_VIDEO_DUAL_UPLOAD</c> for a video.</summary>
        public const string Hd = "HD";

        public const string MediaAlbum = "MEDIA_ALBUM";
        public const string MediaPoll = "MEDIA_POLL";
        public const string HdImageDualUpload = "HD_IMAGE_DUAL_UPLOAD";
        public const string HdVideoDualUpload = "HD_VIDEO_DUAL_UPLOAD";
        public const string HevcVideoDualUpload = "HEVC_VIDEO_DUAL_UPLOAD";

        private static readonly Dictionary<string, AssociationType> ByName = new(StringComparer.Ordinal)
        {
            ["UNKNOWN"] = AssociationType.Unknown,
            ["MEDIA_ALBUM"] = AssociationType.MediaAlbum,
            ["BOT_PLUGIN"] = AssociationType.BotPlugin,
            ["EVENT_COVER_IMAGE"] = AssociationType.EventCoverImage,
            ["STATUS_POLL"] = AssociationType.StatusPoll,
            ["HD_VIDEO_DUAL_UPLOAD"] = AssociationType.HdVideoDualUpload,
            ["STATUS_EXTERNAL_RESHARE"] = AssociationType.StatusExternalReshare,
            ["MEDIA_POLL"] = AssociationType.MediaPoll,
            ["STATUS_ADD_YOURS"] = AssociationType.StatusAddYours,
            ["STATUS_NOTIFICATION"] = AssociationType.StatusNotification,
            ["HD_IMAGE_DUAL_UPLOAD"] = AssociationType.HdImageDualUpload,
            ["STICKER_ANNOTATION"] = AssociationType.StickerAnnotation,
            ["MOTION_PHOTO"] = AssociationType.MotionPhoto,
            ["STATUS_LINK_ACTION"] = AssociationType.StatusLinkAction,
            ["VIEW_ALL_REPLIES"] = AssociationType.ViewAllReplies,
            ["STATUS_ADD_YOURS_AI_IMAGINE"] = AssociationType.StatusAddYoursAiImagine,
            ["STATUS_QUESTION"] = AssociationType.StatusQuestion,
            ["STATUS_ADD_YOURS_DIWALI"] = AssociationType.StatusAddYoursDiwali,
            ["STATUS_REACTION"] = AssociationType.StatusReaction,
            ["HEVC_VIDEO_DUAL_UPLOAD"] = AssociationType.HevcVideoDualUpload,
            ["POLL_ADD_OPTION"] = AssociationType.PollAddOption,
            ["AV1_VIDEO_DUAL_UPLOAD"] = AssociationType.Av1VideoDualUpload,
            ["STREAMED_HD_VIDEO_DUAL_UPLOAD"] = AssociationType.StreamedHdVideoDualUpload,
            ["ORIGINAL_VIDEO_DUAL_UPLOAD"] = AssociationType.OriginalVideoDualUpload,
            ["ORIGINAL_IMAGE_DUAL_UPLOAD"] = AssociationType.OriginalImageDualUpload,
            ["STREAMED_HEVC_VIDEO_DUAL_UPLOAD"] = AssociationType.StreamedHevcVideoDualUpload,
        };

        /// <summary>Every association name (without the <c>HD</c> shortcut) and its value.</summary>
        public static IReadOnlyDictionary<string, AssociationType> All => ByName;

        /// <summary>The value of an association name (the <c>HD</c> shortcut is not a name of its own).</summary>
        public static bool TryGet(string name, out AssociationType type) => ByName.TryGetValue(name, out type);
    }

    /// <summary>
    /// Baileys <c>association</c> option of a media message: links the message to a previously sent one. <see cref="Type"/> is an association
    /// name of <see cref="MessageAssociationTypes"/> (or <c>HD</c>); <see cref="Parent"/> the key of the parent message.
    /// </summary>
    public sealed class MessageAssociationOptions
    {
        public MessageAssociationOptions() { }

        public MessageAssociationOptions(string type, MessageKey parent)
        {
            Type = type;
            Parent = parent;
        }

        /// <summary>Links to <paramref name="parent"/> by its key (Baileys accepts the message or its key).</summary>
        public MessageAssociationOptions(string type, WebMessageInfo parent) : this(type, parent.Key) { }

        /// <summary>An association name (<see cref="MessageAssociationTypes"/>) or <c>HD</c>.</summary>
        public string Type { get; set; } = "";

        /// <summary>The key of the parent message.</summary>
        public MessageKey? Parent { get; set; }
    }
}
