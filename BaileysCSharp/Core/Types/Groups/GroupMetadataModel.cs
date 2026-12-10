using LiteDB;
using Proto;
using BaileysCSharp.Core.Store;

namespace BaileysCSharp.Core.Types.Groups
{
    public class GroupMetadataModel : IMayHaveID
    {
        [BsonId]
        public string ID { get; set; }


        /// <summary>Baileys <c>notify</c>.</summary>
        public string? Notify { get; set; }
        /// <summary>Baileys <c>addressingMode</c>: <c>lid</c> or <c>pn</c> (how the group addresses its members).</summary>
        public string? AddressingMode { get; set; }
        public string? Owner { get; set; }
        public string? OwnerPn { get; set; }
        public string? OwnerUsername { get; set; }
        public string? OwnerCountryCode { get; set; }
        public string? Subject {  get; set; }
        /** group subject owner */
        public string? SubjectOwner { get; set; }
        public string? SubjectOwnerPn { get; set; }
        public string? SubjectOwnerUsername { get; set; }
        /** group subject modification date */
        public ulong? SubjectTime { get; set; }
        public ulong Creation { get; set; }
        public string? Desc { get; set; }
        public string? DescID { get; set; }
        public string? DescOwner { get; set; }
        public string? DescOwnerPn { get; set; }
        public string? DescOwnerUsername { get; set; }
        public ulong? DescTime { get; set; }
        /** if this group is part of a community, the jid of the community */
        public string? LinkedParent { get; set; }
        /** is set when the group only allows admins to change group settings */
        public bool Restrict { get; set; }
        /** is set when the group only allows admins to write messages */
        public bool Announce { get; set; }
        /** is set when the group also allows members to add participants */
        public bool MemberAddMode { get; set; }
        /// <summary>Baileys <c>memberShareGroupHistoryMode</c> (<c>        public bool MemberAddMode { get; set; }lt;member_share_group_history_mode        public bool MemberAddMode { get; set; }gt;</c>): who may send the recent message history to new members, null when the server did not say.</summary>
        public string? MemberShareGroupHistoryMode { get; set; }
        /** Request approval to join the group */
        public bool JoinApprovalMode { get; set; }
        /** is this a community */
        public bool IsCommunity { get; set; }
        /** is this the announce of a community */
        public bool IsCommunityAnnounce { get; set; }
        /** number of group participants */
        public ulong Size { get; set; }
        public GroupParticipantModel[] Participants { get; set; }
        public ulong? EphemeralDuration { get; set; }
        public string? InviteCode { get; set; }
        /** the person who added you */
        public string? Author { get; set; }
        public string? AuthorPn { get; set; }
        public string? AuthorUsername { get; set; }

        public string GetID()
        {
            return ID;
        }
    }
}
