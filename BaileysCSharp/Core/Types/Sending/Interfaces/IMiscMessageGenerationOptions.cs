using Proto;

namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    public interface IMiscMessageGenerationOptions : IMinimalRelayOptions, IMediaUpload
    {
        public ulong Timestamp { get; set; }
        public WebMessageInfo Quoted { get; set; }
        public ulong? EphemeralExpiration { get; set; }
        public List<string>? StatusJidList { get; set; }

        /// <summary>Baileys <c>groupStatus</c>: send to a group as a group status (posts are wrapped in <c>groupStatusMessageV2</c>, reactions and deletes are flagged with <c>&lt;meta is_group_status="true"/&gt;</c>). The jid must be a group.</summary>
        public bool GroupStatus { get; set; }

        /// <summary>Baileys <c>statusMentions</c>: users or groups mentioned in a status sent to <c>status@broadcast</c> (at most <see cref="BaileysCSharp.Core.Utils.GroupStatusUtil.MaxStatusMentions"/>). Each target also gets a mention notice; include the people who should see the status in <see cref="StatusJidList"/>.</summary>
        public List<string>? StatusMentions { get; set; }

    }
}
