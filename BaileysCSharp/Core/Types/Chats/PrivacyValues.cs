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

    /// <summary>Baileys <c>WAPrivacyGroupAddValue</c>.</summary>
    public enum WAPrivacyGroupAddValue
    {
        All,
        Contacts,
        Contact_Blacklist
    }

    /// <summary>Baileys <c>WAPrivacyCallValue</c>.</summary>
    public enum WAPrivacyCallValue
    {
        All,
        Known
    }

    /// <summary>Baileys <c>WAPrivacyMessagesValue</c>.</summary>
    public enum WAPrivacyMessagesValue
    {
        All,
        Contacts
    }
}
