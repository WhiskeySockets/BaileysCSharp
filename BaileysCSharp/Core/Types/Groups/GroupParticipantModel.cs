using LiteDB;
using Proto;

namespace BaileysCSharp.Core.Types.Groups
{
    /// <summary>
    /// Baileys <c>GroupParticipant</c>. <see cref="ID"/> is the jid the group addresses the member by (PN or LID, see
    /// <c>GroupMetadataModel.AddressingMode</c>); <see cref="PhoneNumber"/> / <see cref="Lid"/> carry the other address when the server sent it.
    /// </summary>
    public class GroupParticipantModel
    {
        public string ID { get; set; }

        /// <summary>Baileys <c>admin</c>: <c>admin</c>, <c>superadmin</c> or null.</summary>
        public string? ParticipantType { get; set; }

        /// <summary>Baileys <c>phoneNumber</c>: the PN jid of a member identified by LID.</summary>
        public string? PhoneNumber { get; set; }

        /// <summary>Baileys <c>lid</c>: the LID of a member identified by PN.</summary>
        public string? Lid { get; set; }

        /// <summary>Baileys <c>username</c>.</summary>
        public string? Username { get; set; }
    }
}
