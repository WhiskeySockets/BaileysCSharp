using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Types.Groups
{
    /// <summary>One entry of Baileys <c>communityFetchLinkedGroups</c>' <c>linkedGroups</c>.</summary>
    public class LinkedGroupInfo
    {
        public string? Id { get; set; }
        public string Subject { get; set; } = "";
        public long? Creation { get; set; }
        public string? Owner { get; set; }
        public long? Size { get; set; }
    }

    /// <summary>The result of Baileys <c>communityFetchLinkedGroups</c>.</summary>
    public class CommunityLinkedGroups
    {
        public string CommunityJid { get; set; } = "";
        public bool IsCommunity { get; set; }
        public List<LinkedGroupInfo> LinkedGroups { get; set; } = new();
    }

    /// <summary>One affected participant of <c>communityParticipantsUpdate</c> / <c>communityRequestParticipantsUpdate</c> (<see cref="Content"/> only for the former).</summary>
    public class CommunityParticipantResult
    {
        /// <summary>The <c>error</c> attribute or <c>200</c>.</summary>
        public string Status { get; set; } = "200";
        public string? Jid { get; set; }
        public BinaryNode? Content { get; set; }
    }
}
