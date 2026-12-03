using LiteDB;
using Proto;
using System.Collections;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Chats
{

    public class StatusResult
    {
        public string Status { get; set; }
        public ulong SetAt { get; set; }
    }
}
