using LiteDB;
using Proto;
using System.Collections;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Chats
{

    public enum WAPrivacyValue
    {
        All,
        Contacts,
        Contact_Blacklist,
        None
    }

    public enum WAPrivacyOnlineValue
    {
        All,
        Match_Last_Seen
    }

    public enum WAReadReceiptsValue
    {
        All,
        None
    }
}
