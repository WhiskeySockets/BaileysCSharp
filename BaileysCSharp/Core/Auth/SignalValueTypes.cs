using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>One entry of an app-state hash: the value MAC for an index MAC (Baileys <c>LTHashState.indexValueMap</c>).</summary>
    public sealed class LTHashIndexValue
    {
        [JsonPropertyName("valueMac")]
        public byte[] ValueMac { get; set; } = [];
    }

    /// <summary>Baileys <c>LTHashState</c> (<c>Types/Auth.ts</c>): the app-state-sync-version value.</summary>
    public sealed class LTHashState
    {
        [JsonPropertyName("version")]
        public long Version { get; set; }

        [JsonPropertyName("hash")]
        public byte[] Hash { get; set; } = new byte[128];

        [JsonPropertyName("indexValueMap")]
        public Dictionary<string, LTHashIndexValue> IndexValueMap { get; set; } = new();

        internal LTHashState DeepClone() => new()
        {
            Version = Version,
            Hash = (byte[])Hash.Clone(),
            IndexValueMap = IndexValueMap.ToDictionary(
                kv => kv.Key,
                kv => new LTHashIndexValue { ValueMac = (byte[])kv.Value.ValueMac.Clone() })
        };
    }

    /// <summary>Baileys <c>tctoken</c> value: <c>{ token, timestamp?, senderTimestamp? }</c>.</summary>
    public sealed class TcTokenEntry
    {
        [JsonPropertyName("token")]
        public byte[] Token { get; set; } = [];

        [JsonPropertyName("timestamp")]
        [JsonConverter(typeof(BaileysCSharp.Core.Utils.Json.LenientStringConverter))]
        public string? Timestamp { get; set; }

        [JsonPropertyName("senderTimestamp")]
        public long? SenderTimestamp { get; set; }

        internal TcTokenEntry DeepClone() => new()
        {
            Token = (byte[])Token.Clone(),
            Timestamp = Timestamp,
            SenderTimestamp = SenderTimestamp
        };
    }
}
