using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Chats
{
    public class OnWhatsAppResult
    {
        public bool Exists { get; set; }
        public string Jid { get; set; }

        public OnWhatsAppResult(string jid, bool exists)
        {
            Jid = jid;
            Exists = exists;
        }

        public OnWhatsAppResult(BinaryNode node)
        {
            var contact = GetBinaryNodeChild(node, "contact");
            Exists = contact?.getattr("type") == "in";
            Jid = node.getattr("jid") ?? "";
        }
    }
}
