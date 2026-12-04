using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.WAUSync.Protocols
{
    /// <summary>Baileys <c>USyncLIDProtocol</c>: the LID of a phone number user. Parsed value: the LID jid (<c>val</c> attribute).</summary>
    public sealed class USyncLidProtocol : IUSyncQueryProtocol
    {
        public string Name => "lid";

        public BinaryNode GetQueryElement() => new BinaryNode("lid");

        public BinaryNode? GetUserElement(USyncUser user)
        {
            if (string.IsNullOrEmpty(user.Lid))
            {
                return null;
            }

            var node = new BinaryNode("lid");
            node.attrs["jid"] = user.Lid;
            return node;
        }

        public object? Parse(BinaryNode node) => node.tag == "lid" ? node.getattr("val") : null;
    }
}
