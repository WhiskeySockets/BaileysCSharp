using System.Text;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.WAUSync.Protocols
{
    /// <summary>Baileys <c>USyncUsernameProtocol</c>. Parsed value: the username.</summary>
    public sealed class USyncUsernameProtocol : IUSyncQueryProtocol
    {
        public string Name => "username";

        public BinaryNode GetQueryElement() => new BinaryNode("username");

        public BinaryNode? GetUserElement(USyncUser user) => null;

        public object? Parse(BinaryNode node)
        {
            if (node.tag != "username")
            {
                return null;
            }

            AssertNodeErrorFree(node);
            return node.content switch
            {
                string s => s,
                byte[] b => Encoding.UTF8.GetString(b),
                _ => null
            };
        }
    }
}
