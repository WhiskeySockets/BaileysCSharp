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
    }
}
