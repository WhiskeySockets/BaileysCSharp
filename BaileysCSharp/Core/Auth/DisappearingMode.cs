

using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Auth
{


    public class DisappearingMode
    {
        [JsonPropertyName("ephemeralExpiration")]
        public ulong EphemeralExpiration { get; set; }
        [JsonPropertyName("ephemeralSettingTimestamp")]
        public ulong EphemeralSettingTimestamp { get; set; }

    }
}
