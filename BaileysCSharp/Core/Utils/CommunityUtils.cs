using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Baileys v7 communities.ts <c>extractCommunityMetadata</c>.</summary>
    public static class CommunityUtils
    {
        /// <summary>
        /// Baileys <c>extractCommunityMetadata</c>: metadata of the <c>community</c> child of <paramref name="result"/>. Unlike
        /// <see cref="GroupUtils.ExtractGroupMetadata"/> it has no PN/LID cross fields, takes <c>addressing_mode</c> as sent and reads the community
        /// announcement group from <c>default_sub_community</c>.
        /// </summary>
        /// <remarks>
        /// Deviation from Baileys: WhatsApp answers the community metadata query with a <c>group</c> node, not a <c>community</c> node (Baileys v7
        /// throws on that). A <c>community</c> child is parsed as in Baileys; otherwise the <c>group</c> child is parsed with
        /// <see cref="GroupUtils.ExtractGroupMetadata"/> (LID/PN participant fields, <c>parent</c> =&gt; IsCommunity, linked parent, ...).
        /// Only when neither exists a <see cref="Boom"/> is thrown.
        /// </remarks>
        public static GroupMetadataModel ExtractCommunityMetadata(BinaryNode result)
        {
            var community = GetBinaryNodeChild(result, "community");
            if (community == null)
            {
                var group = GetBinaryNodeChild(result, "group")
                    ?? throw new Boom("Invalid community metadata response: missing <community> or <group> node", new BoomData(500) { Payload = result });
                var meta = GroupUtils.ExtractGroupMetadata(result);
                // a community's announcement group is flagged default_sub_community in community nodes; accept it here too
                if (GetBinaryNodeChild(group, "default_sub_community") != null) meta.IsCommunityAnnounce = true;
                return meta;
            }

            var descChild = GetBinaryNodeChild(community, "description");
            string? desc = null, descId = null;
            if (descChild != null)
            {
                desc = BusinessUtils.ChildString(descChild, "body");
                descId = descChild.getattr("id");
            }

            var rawId = community.getattr("id");
            var communityId = !string.IsNullOrEmpty(rawId) && rawId.Contains('@') ? rawId : JidUtils.JidEncode(rawId ?? "", "g.us");
            var eph = GetBinaryNodeChild(community, "ephemeral")?.getattr("expiration");
            var memberAddMode = BusinessUtils.ChildString(community, "member_add_mode") == "all_member_add";
            var participantNodes = GetBinaryNodeChildren(community, "participant");
            var creator = community.getattr("creator");

            return new GroupMetadataModel
            {
                ID = communityId,
                Subject = community.getattr("subject") ?? "",
                SubjectOwner = community.getattr("s_o"),
                SubjectTime = OrZero(community.getattr("s_t")),
                Size = (ulong)participantNodes.Length,
                Creation = OrZero(community.getattr("creation")),
                Owner = !string.IsNullOrEmpty(creator) ? JidUtils.JidNormalizedUser(creator) : null,
                Desc = desc,
                DescID = descId,
                LinkedParent = NullIfEmpty(GetBinaryNodeChild(community, "linked_parent")?.getattr("jid")),
                Restrict = GetBinaryNodeChild(community, "locked") != null,
                Announce = GetBinaryNodeChild(community, "announcement") != null,
                IsCommunity = GetBinaryNodeChild(community, "parent") != null,
                IsCommunityAnnounce = GetBinaryNodeChild(community, "default_sub_community") != null,
                JoinApprovalMode = GetBinaryNodeChild(community, "membership_approval_mode") != null,
                MemberAddMode = memberAddMode,
                Participants = participantNodes.Select(p => new GroupParticipantModel
                {
                    ID = p.getattr("jid")!,
                    ParticipantType = NullIfEmpty(p.getattr("type")),
                }).ToArray(),
                EphemeralDuration = !string.IsNullOrEmpty(eph) ? eph.ToUInt64() : null,
                AddressingMode = BusinessUtils.ChildString(community, "addressing_mode"),
            };
        }

        private static ulong OrZero(string? value) => string.IsNullOrEmpty(value) ? 0UL : value.ToUInt64();

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    }
}
