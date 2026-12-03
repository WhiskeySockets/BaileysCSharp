using Proto;
using System.Diagnostics.CodeAnalysis;
using BaileysCSharp.Core.Signal.LibSignal;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace BaileysCSharp.Core.Auth
{

    public class Account
    {
        [JsonPropertyName("details")]
        public byte[] Details { get; set; }

        [JsonPropertyName("accountSignatureKey")]
        public byte[] AccountSignatureKey { get; set; }

        [JsonPropertyName("accountSignature")]
        public byte[] AccountSignature { get; set; }

        [JsonPropertyName("deviceSignature")]
        public byte[] DeviceSignature { get; set; }
    }
}
