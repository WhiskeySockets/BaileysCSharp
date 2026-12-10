namespace BaileysCSharp.Core.Types.Sending.NonMedia
{
    /// <summary>Baileys <c>PollMessageOptions.contentType</c>.</summary>
    public enum PollMessageContentType
    {
        Text,
        Image,
    }

    /// <summary>
    /// Baileys <c>poll</c> content: a poll in a chat or group. For an image poll set <see cref="ContentType"/> to <see cref="PollMessageContentType.Image"/>
    /// and <see cref="OptionImageHashes"/> (the SHA-256 of each option image), then send each option image with a <c>MEDIA_POLL</c> association to the poll.
    /// </summary>
    public class PollMessageContent : AnyMessageContent
    {
        public string Name { get; set; } = "";

        public List<string> Values { get; set; } = new();

        /// <summary>How many options can be selected (0 to <c>Values.Count</c>, default 0). One selects <c>pollCreationMessageV3</c>.</summary>
        public int SelectableCount { get; set; }

        /// <summary>Text or image options; null leaves the content type unset, as Baileys does.</summary>
        public PollMessageContentType? ContentType { get; set; }

        /// <summary>Required for an image poll: the SHA-256 digest (32 bytes) of each option image, in the order of <see cref="Values"/>.</summary>
        public List<byte[]>? OptionImageHashes { get; set; }

        /// <summary>32 byte message secret to encrypt poll selections (random when null).</summary>
        public byte[]? MessageSecret { get; set; }

        /// <summary>Poll v2: for community announcement groups.</summary>
        public bool ToAnnouncementGroup { get; set; }
    }
}
