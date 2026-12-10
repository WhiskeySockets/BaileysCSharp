using System.Text.Json;
using System.Text.Json.Serialization;
using BaileysCSharp.Core.Utils.Json;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>
    /// <c>{ "valueMac": Buffer }</c>; also reads the shape older versions of this library wrote, where the map value was the bare
    /// value MAC (a base64 string).
    /// </summary>
    internal sealed class LTHashIndexValueConverter : JsonConverter<LTHashIndexValue>
    {
        public override LTHashIndexValue? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            var target = root;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in root.EnumerateObject())
                    if (string.Equals(p.Name, "valueMac", StringComparison.OrdinalIgnoreCase)) { target = p.Value; break; }
            }
            if (!BufferJson.TryReadBytes(target, out var bytes)) throw new JsonException("Invalid indexValueMap entry.");
            return new LTHashIndexValue { ValueMac = bytes };
        }

        public override void Write(Utf8JsonWriter writer, LTHashIndexValue value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteStartObject("valueMac");
            writer.WriteString("type", "Buffer");
            writer.WriteString("data", Convert.ToBase64String(value.ValueMac));
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
    }

    /// <summary>One entry of an app-state hash: the value MAC for an index MAC (Baileys <c>LTHashState.indexValueMap</c>).</summary>
    [JsonConverter(typeof(LTHashIndexValueConverter))]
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

    /// <summary>
    /// Baileys <c>MessageSecretRecord</c>: the <c>messageContextInfo.messageSecret</c> of one message, stored under the <c>message-secret</c> key type
    /// with an id from <c>MessageSecretStore.GetKeyId</c> (chat, sender and message id). Poll votes, event responses, encrypted reactions and
    /// comments, edits and bot replies are encrypted with the secret of the message they point at.
    /// </summary>
    public sealed class MessageSecretRecord
    {
        /// <summary>the 32-byte secret</summary>
        [JsonPropertyName("secret")]
        public byte[] Secret { get; set; } = [];

        /// <summary>when the message was sent, in seconds; enables the message edit window check</summary>
        [JsonPropertyName("timestampS")]
        public long? TimestampS { get; set; }

        /// <summary>when the message expires, in seconds: send time plus the disappearing timer, or plus 24 hours for a status. Unset for messages that do not expire</summary>
        [JsonPropertyName("expiresAtS")]
        public long? ExpiresAtS { get; set; }

        internal MessageSecretRecord DeepClone() => new() { Secret = (byte[])Secret.Clone(), TimestampS = TimestampS, ExpiresAtS = ExpiresAtS };
    }
}
