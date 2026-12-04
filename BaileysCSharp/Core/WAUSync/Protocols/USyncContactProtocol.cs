using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.WAUSync.Protocols
{
    /// <summary>Baileys <c>USyncContactProtocol</c>: is a phone number / username registered. Parsed value: <see cref="bool"/>.</summary>
    public sealed class USyncContactProtocol : IUSyncQueryProtocol
    {
        public string Name => "contact";

        public BinaryNode GetQueryElement() => new BinaryNode("contact");

        public BinaryNode? GetUserElement(USyncUser user)
        {
            if (!string.IsNullOrEmpty(user.Phone))
            {
                return new BinaryNode("contact") { content = user.Phone };
            }

            if (!string.IsNullOrEmpty(user.Username))
            {
                var node = new BinaryNode("contact");
                node.attrs["username"] = user.Username;
                if (!string.IsNullOrEmpty(user.UsernameKey)) node.attrs["pin"] = user.UsernameKey;
                if (!string.IsNullOrEmpty(user.Lid)) node.attrs["lid"] = user.Lid;
                return node;
            }

            if (!string.IsNullOrEmpty(user.Type))
            {
                var node = new BinaryNode("contact");
                node.attrs["type"] = user.Type;
                return node;
            }

            return new BinaryNode("contact");
        }

        public object? Parse(BinaryNode node)
        {
            if (node.tag == "contact")
            {
                AssertNodeErrorFree(node);
                return node.getattr("type") == "in";
            }

            return false;
        }
    }
}
