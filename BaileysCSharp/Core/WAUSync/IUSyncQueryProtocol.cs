using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.WAUSync
{
    /// <summary>Baileys <c>USyncQueryProtocol</c>: one feature of a usync query.</summary>
    public interface IUSyncQueryProtocol
    {
        /// <summary>Key of the parsed value in <see cref="USyncQueryResultItem.Values"/> (also the tag of the result child that is parsed).</summary>
        string Name { get; }

        /// <summary>Child of the <c>query</c> node announcing the protocol.</summary>
        BinaryNode GetQueryElement();

        /// <summary>Child of a <c>user</c> node, or null when the protocol adds nothing for this user.</summary>
        BinaryNode? GetUserElement(USyncUser user);

        /// <summary>Parses the result child of a user; null means "nothing" and the entry is dropped.</summary>
        object? Parse(BinaryNode node);
    }
}
