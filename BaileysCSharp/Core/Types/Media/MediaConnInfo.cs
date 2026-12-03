using Proto;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.JidUtils;
using static BaileysCSharp.Core.Utils.MediaMessageUtil;
using static Proto.Message.Types;

namespace BaileysCSharp.Core.Types.Media
{

    public class MediaConnInfo
    {
        public string? Auth { get; set; }
        public ulong? Ttl { get; set; }

        public MediaHost[] Hosts { get; set; }
        public DateTime FetchDate { get; set; }
    }
}
