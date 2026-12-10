using System.Security.Cryptography;
using System.Text;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>The poll branch of Baileys <c>generateWAMessageContent</c>, shared by chats, groups and channels.</summary>
    public static class PollMessageUtil
    {
        /// <summary>
        /// The <c>optionHash</c> of an image poll option: <c>sha256(sha256(name).hex + base64(imageHash)).hex</c>. WhatsApp matches the option
        /// against the <c>fileSha256</c> of its image child using this hash.
        /// </summary>
        public static string ComputeOptionHash(string optionName, byte[] imageHash)
        {
            var nameHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(optionName))).ToLowerInvariant();
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nameHash + Convert.ToBase64String(imageHash)))).ToLowerInvariant();
        }

        /// <summary>
        /// Builds a poll message: <c>pollCreationMessageV2</c> for an announcement group, <c>pollCreationMessageV3</c> for a single select or
        /// image poll (as WA Web), <c>pollCreationMessage</c> for a multiple choice poll, with a random 32 byte message secret unless one is given.
        /// </summary>
        public static Message BuildPoll(string name, IReadOnlyList<string> values, int selectableCount, PollMessageContentType? contentType,
            IReadOnlyList<byte[]>? optionImageHashes, byte[]? messageSecret, bool toAnnouncementGroup)
        {
            if (values == null)
            {
                throw new Boom("Invalid poll values", new BoomData(400));
            }

            if (selectableCount < 0 || selectableCount > values.Count)
            {
                throw new Boom($"poll.selectableCount in poll should be >= 0 and <= {values.Count}", new BoomData(400));
            }

            var isImage = contentType == PollMessageContentType.Image;
            if ((isImage || optionImageHashes != null)
                && (!isImage || optionImageHashes == null || optionImageHashes.Count != values.Count
                    || values.Select((_, index) => optionImageHashes[index]?.Length != 32).Any(invalid => invalid)))
            {
                throw new Boom("Provide one SHA-256 image digest per image poll option", new BoomData(400));
            }

            var creation = new Message.Types.PollCreationMessage
            {
                Name = name ?? "",
                SelectableOptionsCount = (uint)selectableCount,
            };
            if (contentType != null)
            {
                creation.PollContentType = isImage ? Message.Types.PollContentType.Image : Message.Types.PollContentType.Text;
            }

            for (var index = 0; index < values.Count; index++)
            {
                var option = new Message.Types.PollCreationMessage.Types.Option { OptionName = values[index] };
                var imageHash = optionImageHashes?[index];
                if (imageHash != null)
                {
                    option.OptionHash = ComputeOptionHash(values[index], imageHash);
                }
                creation.Options.Add(option);
            }

            var m = new Message
            {
                MessageContextInfo = new MessageContextInfo
                {
                    MessageSecret = ByteString.CopyFrom(messageSecret is { Length: > 0 } ? messageSecret : RandomNumberGenerator.GetBytes(32)),
                },
            };
            if (toAnnouncementGroup)
            {
                // poll v2 is for community announcement groups (single select and multiple)
                m.PollCreationMessageV2 = creation;
            }
            else if (selectableCount == 1 || isImage)
            {
                // WA Web uses v3 for single select and image polls
                m.PollCreationMessageV3 = creation;
            }
            else
            {
                // poll for multiple choice polls
                m.PollCreationMessage = creation;
            }

            return m;
        }
    }
}
