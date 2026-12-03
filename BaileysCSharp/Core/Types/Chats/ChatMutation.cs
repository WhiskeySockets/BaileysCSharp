using LiteDB;
using Proto;
using System.Collections;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Chats
{

    public class WAPatchName
    {
        public const string CriticalBlock = "critical_block";
        public const string CriticalUnblockLow = "critical_unblock_low";
        public const string RegularHigh = "regular_high";
        public const string RegularLow = "regular_low";
        public const string Regular = "regular";
    }


    public class ChatMutation
    {
        public SyncActionData SyncAction { get; set; }
        public string[] Index { get; set; }
    }

    public class ChatMutationMap : IEnumerable<string>
    {
        private List<KeyValuePair<string, ChatMutation>> Items { get; set; }
        private Dictionary<string, int> AddCount { get; set; }
        private Dictionary<string, int> GetCount { get; set; }

        public ChatMutationMap()
        {
            Items = new List<KeyValuePair<string, ChatMutation>>();
            AddCount = new Dictionary<string, int>();
            GetCount = new Dictionary<string, int>();
        }

        public IEnumerator<string> GetEnumerator()
        {
            var items = Items.Select(x => x.Key).ToList();

            return items.AsEnumerable().GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        public void Assign(ChatMutationMap mutationMap)
        {
            foreach (var item in mutationMap)
            {
                this[item] = mutationMap[item];
            }
        }

        public ChatMutation this[string key]
        {
            get
            {
                if (GetCount.TryGetValue(key, out var count))
                {
                    GetCount[key] = count + 1;
                }
                else
                {
                    GetCount[key] = 0;
                }
                var matching = Items.Where(x => x.Key == key);
                return matching.Skip(GetCount[key]).FirstOrDefault().Value;
            }
            set
            {
                if (AddCount.TryGetValue(key, out var count))
                {
                    AddCount[key] = count + 1;
                }
                else
                {
                    AddCount[key] = 1;
                }
                Items.Add(new KeyValuePair<string, ChatMutation>(key, value));
            }
        }
    }

    public class WAPatchCreate
    {
        public SyncActionValue SyncAction { get; set; }
        public string[] Index { get; set; }
        public string Type { get; set; }
        public long ApiVersion { get; set; }
        public SyncdMutation.Types.SyncdOperation Operation { get; set; }
    }
}
