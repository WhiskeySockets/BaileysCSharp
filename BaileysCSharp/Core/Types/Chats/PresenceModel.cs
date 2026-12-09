using LiteDB;
using Proto;
using System.Collections;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Chats
{

    public enum WAPresence
    {
        Unavailable,
        Available,
        Composing,
        Recording,
        Paused

    }

    public class PresenceData
    {
        public WAPresence LastKnownPresence { get; set; }
        public ulong? LastSeen { get; set; }
    }

    public class PresenceModel
    {
        public string ID { get; set; }
        public PresenceModel()
        {
            Presences = new Dictionary<string, PresenceData>();
        }

        public Dictionary<string, PresenceData> Presences { get; set; }

        internal static bool TryMap(string? tag, out WAPresence presence)
        {
            presence = WAPresence.Unavailable;
            return tag != null && Known.TryGetValue(tag, out presence);
        }

        private static readonly Dictionary<string, WAPresence> Known = new()
        {
            {"unavailable", WAPresence.Unavailable },
            {"available", WAPresence.Available },
            {"composing", WAPresence.Composing },
            {"recording", WAPresence.Recording },
            {"paused", WAPresence.Paused },
        };

        internal static WAPresence Map(string tag)
        {
            var dict = new Dictionary<string, WAPresence>()
            {
                {"unavailable", WAPresence.Unavailable },
                {"available", WAPresence.Available },
                {"composing", WAPresence.Composing },
                {"recording", WAPresence.Recording },
                {"paused", WAPresence.Paused },
            };
            return dict[tag];
        }
    }
}
