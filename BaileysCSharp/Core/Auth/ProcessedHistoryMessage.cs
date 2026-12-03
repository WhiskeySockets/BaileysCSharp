using Proto;
using System.Diagnostics.CodeAnalysis;
using BaileysCSharp.Core.Signal.LibSignal;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace BaileysCSharp.Core.Auth
{
    //public class ProcessedHistoryMessageKey
    //{
    //    [JsonProperty("remoteJid")]
    //    public string RemoteJid { get; set; }

    //    [JsonProperty("fromMe")]
    //    public bool FromMe { get; set; }

    //    [JsonProperty("id")]
    //    public string Id { get; set; }
    //}

    public class ProcessedHistoryMessage
    {
        [JsonPropertyName("key")]
        public MessageKey Key { get; set; }

        [JsonPropertyName("messageTimestamp")]
        public ulong MessageTimestamp { get; set; }
    }
}
