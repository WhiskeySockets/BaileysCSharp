using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.WAUSync.Protocols
{
    /// <summary>Baileys <c>KeyIndexData</c>.</summary>
    public sealed record KeyIndexData(long Timestamp, byte[]? SignedKeyIndex, long? ExpectedTimestamp);

    /// <summary>Baileys <c>DeviceListData</c>.</summary>
    public sealed record DeviceListData(uint Id, uint KeyIndex, bool IsHosted);

    /// <summary>Baileys <c>ParsedDeviceInfo</c>. Parsed value of <see cref="USyncDeviceProtocol"/>.</summary>
    public sealed class DeviceInfo
    {
        public List<DeviceListData> DeviceList { get; } = new();
        public KeyIndexData? KeyIndex { get; set; }
    }

    /// <summary>Baileys <c>USyncDeviceProtocol</c> (devices v2).</summary>
    public sealed class USyncDeviceProtocol : IUSyncQueryProtocol
    {
        public string Name => "devices";

        public BinaryNode GetQueryElement()
        {
            var node = new BinaryNode("devices");
            node.attrs["version"] = "2";
            return node;
        }

        public BinaryNode? GetUserElement(USyncUser user) => null;

        public object? Parse(BinaryNode node)
        {
            var info = new DeviceInfo();
            if (node.tag != "devices")
            {
                return info;
            }

            AssertNodeErrorFree(node);
            var deviceListNode = GetBinaryNodeChild(node, "device-list");
            var keyIndexNode = GetBinaryNodeChild(node, "key-index-list");

            if (deviceListNode?.content is BinaryNode[] devices)
            {
                foreach (var device in devices)
                {
                    if (device.tag != "device") continue;
                    uint.TryParse(device.getattr("id"), out var id);
                    uint.TryParse(device.getattr("key-index"), out var keyIndex);
                    info.DeviceList.Add(new DeviceListData(id, keyIndex, device.getattr("is_hosted") == "true"));
                }
            }

            if (keyIndexNode?.tag == "key-index-list")
            {
                long.TryParse(keyIndexNode.getattr("ts"), out var ts);
                long? expected = long.TryParse(keyIndexNode.getattr("expected_ts"), out var e) ? e : null;
                info.KeyIndex = new KeyIndexData(ts, keyIndexNode.content as byte[], expected);
            }

            return info;
        }
    }
}
