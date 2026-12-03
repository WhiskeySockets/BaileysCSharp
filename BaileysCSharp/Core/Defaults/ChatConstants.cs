using BaileysCSharp.Core.Types.Chats;
using LiteDB;
using Proto;
using System.Collections;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Defaults
{

    public class ChatConstants
    {
        public static string[] ALL_WA_PATCH_NAMES = [WAPatchName.CriticalBlock, WAPatchName.CriticalUnblockLow, WAPatchName.RegularHigh, WAPatchName.RegularLow, WAPatchName.Regular];
    }
}
