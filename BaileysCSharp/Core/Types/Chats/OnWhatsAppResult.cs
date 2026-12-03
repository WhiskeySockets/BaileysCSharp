using BaileysCSharp.Core.WABinary;
using LiteDB;
using Proto;
using System.Collections;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Chats
{

    public class OnWhatsAppResult
    {
        public bool Exists { get; set; }
        public string Jid { get; set; }

        public OnWhatsAppResult(BinaryNode node)
        {
            var contact = GetBinaryNodeChild(node, "contact");
            Exists = contact?.getattr("type") == "in";
            Jid = node.getattr("jid") ?? "";
        }
    }
}
