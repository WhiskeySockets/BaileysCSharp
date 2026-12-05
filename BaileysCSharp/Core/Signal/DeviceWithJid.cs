using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Signal
{
    /// <summary>Baileys <c>DeviceWithJid</c>: a device with its wire jid (LID server for users requested by LID).</summary>
    public class DeviceWithJid : FullJid
    {
        public string Jid { get; set; } = "";

        public static DeviceWithJid From(FullJid device, string? server = null)
            => new()
            {
                User = device.User,
                Device = device.Device,
                Server = server ?? device.Server,
                DomainType = device.DomainType,
                Jid = JidEncode(device.User, server ?? device.Server, device.Device),
            };
    }
}
