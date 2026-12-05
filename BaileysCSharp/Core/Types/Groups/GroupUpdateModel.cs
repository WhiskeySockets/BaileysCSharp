using Google.Protobuf;
using LiteDB;
using Proto;

namespace BaileysCSharp.Core.Types.Groups
{


    public class GroupUpdateModel
    {
        public GroupUpdateModel(string jid, GroupMetadataModel update)
        {
            Jid = jid;
            Update = update;
        }

        public string Jid { get; }
        public GroupMetadataModel Update { get; }
    }

    /// <summary>
    /// <c>group-participants.update</c>. <see cref="Participant"/> is the acting author (kept for compatibility, equals <see cref="Author"/>);
    /// <see cref="Participants"/> are the affected members (Baileys <c>participants</c>), with LID/PN cross references when the server sent them.
    /// </summary>
    public class GroupParticipantUpdateModel
    {
        public GroupParticipantUpdateModel(string jid, string participant, string action)
        {
            Jid = jid;
            Participant = participant;
            Action = action;
        }

        public string Jid { get; }
        public string Participant { get; }
        public string Action { get; }

        /// <summary>Baileys <c>author</c>.</summary>
        public string Author => Participant;
        public string? AuthorPn { get; init; }
        public string? AuthorUsername { get; init; }

        /// <summary>The affected members (empty when the producer only knew the author).</summary>
        public IReadOnlyList<GroupParticipantModel> Participants { get; init; } = [];
    }
}
