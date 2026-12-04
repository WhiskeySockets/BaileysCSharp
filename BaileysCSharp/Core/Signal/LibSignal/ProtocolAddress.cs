using System.Text.Json.Serialization;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    /// <summary>
    /// libsignal address. Built from a jid it follows Baileys <c>jidToSignalProtocolAddress</c>: the name is the jid user, suffixed
    /// with <c>_&lt;domainType&gt;</c> for every non-PN domain (LID <c>user_1</c>, hosted <c>user_128</c>, hosted LID <c>user_129</c>), the
    /// device id is the jid device (0 when absent). The string form is <c>name.deviceId</c>, the id of the stored session.
    /// </summary>
    public class ProtocolAddress
    {
        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("deviceId")]
        public long DeviceID { get; set; }

        public ProtocolAddress()
        {

        }
        public ProtocolAddress(string jid) : this(JidDecode(jid) ?? throw new ArgumentException($"Cannot derive a signal address from jid \"{jid}\"", nameof(jid)))
        {

        }

        public ProtocolAddress(FullJid jid)
        {
            if (string.IsNullOrEmpty(jid.User))
            {
                throw new ArgumentException($"JID decoded but user is empty (server: \"{jid.Server}\", device: {jid.Device})", nameof(jid));
            }

            if (jid.Device == 99 && jid.Server != "hosted" && jid.Server != "hosted.lid")
            {
                throw new ArgumentException($"Unexpected non-hosted device JID with device 99. This ID seems invalid. ID: {jid.User}:{jid.Device}@{jid.Server}", nameof(jid));
            }

            var domainType = jid.DomainType ?? Domains.Whatsapp;
            Name = domainType != Domains.Whatsapp ? $"{jid.User}_{domainType}" : jid.User;
            DeviceID = jid.Device ?? 0;
        }

        /// <summary>Address with an explicit name (already carrying any domain suffix) and device.</summary>
        public ProtocolAddress(string name, long deviceId)
        {
            Name = name;
            DeviceID = deviceId;
        }

        public override string ToString()
        {
            return $"{Name}.{DeviceID}";
        }
    }

}
