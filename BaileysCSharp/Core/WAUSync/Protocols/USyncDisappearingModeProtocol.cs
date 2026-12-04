using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.WAUSync.Protocols
{
    /// <summary>Baileys <c>DisappearingModeData</c>: default disappearing duration in seconds (0 = off) and when it was set.</summary>
    public sealed record DisappearingModeData(long Duration, DateTimeOffset SetAt);

    /// <summary>Baileys <c>USyncDisappearingModeProtocol</c>.</summary>
    public sealed class USyncDisappearingModeProtocol : IUSyncQueryProtocol
    {
        public string Name => "disappearing_mode";

        public BinaryNode GetQueryElement() => new BinaryNode("disappearing_mode");

        public BinaryNode? GetUserElement(USyncUser user) => null;

        public object? Parse(BinaryNode node)
        {
            if (node.tag != "disappearing_mode")
            {
                return null;
            }

            AssertNodeErrorFree(node);
            long.TryParse(node.getattr("duration"), out var duration);
            return new DisappearingModeData(duration, USyncStatusProtocol.UnixSeconds(node.getattr("t")));
        }
    }
}
