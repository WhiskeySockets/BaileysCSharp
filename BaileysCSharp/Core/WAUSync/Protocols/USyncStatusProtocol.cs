using System.Text;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.WAUSync.Protocols
{
    /// <summary>Baileys <c>StatusData</c>: the about text (null when none, empty when the user hides it) and when it was set.</summary>
    public sealed record StatusData(string? Status, DateTimeOffset SetAt);

    /// <summary>Baileys <c>USyncStatusProtocol</c>.</summary>
    public sealed class USyncStatusProtocol : IUSyncQueryProtocol
    {
        public string Name => "status";

        public BinaryNode GetQueryElement() => new BinaryNode("status");

        public BinaryNode? GetUserElement(USyncUser user) => null;

        public object? Parse(BinaryNode node)
        {
            if (node.tag != "status")
            {
                return null;
            }

            AssertNodeErrorFree(node);
            var status = node.content switch
            {
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                string s => s,
                _ => null
            };
            var setAt = UnixSeconds(node.getattr("t"));

            if (string.IsNullOrEmpty(status))
            {
                status = node.getattr("code") is { } code && int.TryParse(code, out var c) && c == 401 ? "" : null;
            }

            return new StatusData(status, setAt);
        }

        internal static DateTimeOffset UnixSeconds(string? value)
        {
            long.TryParse(value, out var seconds);
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
    }
}
