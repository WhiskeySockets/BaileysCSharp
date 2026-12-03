

using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Auth
{


    public class DisappearingMode
    {
        [JsonPropertyName("ephemeralExpiration")]
        [JsonConverter(typeof(LenientUInt64Converter))]
        public ulong EphemeralExpiration { get; set; }
        [JsonPropertyName("ephemeralSettingTimestamp")]
        [JsonConverter(typeof(LenientUInt64Converter))]
        public ulong EphemeralSettingTimestamp { get; set; }

    }
}
