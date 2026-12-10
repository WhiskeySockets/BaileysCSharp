namespace BaileysCSharp.Core.Types.Groups
{
    /// <summary>
    /// Baileys <c>GroupMemberShareHistoryMode</c>: the values of <see cref="GroupMetadataModel.MemberShareGroupHistoryMode"/> that the server
    /// is known to send. The metadata keeps the string as received, so a newer value is not lost.
    /// </summary>
    public static class GroupMemberShareHistoryModes
    {
        public const string AdminShare = "admin_share";
        public const string AllMemberShare = "all_member_share";
        public const string AllMemberShareToggleOn = "all_member_share_toggle_on";
    }

    /// <summary>Who may send the recent message history to new members of a group (<c>groupMemberShareHistoryMode</c>, <c>GroupCreateOptions.MemberShareGroupHistoryMode</c>).</summary>
    public enum MemberShareHistoryMode
    {
        /// <summary>Only admins may send the history (<c>admin_share</c>).</summary>
        AdminShare = 1,
        /// <summary>Every member may send the history (<c>all_member_share</c>).</summary>
        AllMemberShare = 2,
    }

    /// <summary>Baileys <c>GroupCreateOptions</c>.</summary>
    public class GroupCreateOptions
    {
        /// <summary>
        /// Sent as <c>&lt;member_share_group_history_mode&gt;</c> inside <c>&lt;create&gt;</c>. WA Web always sends it and defaults to
        /// <c>all_member_share</c>; Baileys only sends it when set.
        /// </summary>
        public MemberShareHistoryMode? MemberShareGroupHistoryMode { get; set; }
    }
}
