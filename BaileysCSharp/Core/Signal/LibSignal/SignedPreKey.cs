using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using BaileysCSharp.Core.Signal.LibSignal;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    public class SignedPreKey : PreKeyPair
    {
        public byte[] Signature { get; set; }

        /// <summary>Baileys <c>SignedKeyPair.timestampS</c> (optional).</summary>
        public long? TimestampS { get; set; }
    }
    
    //For Compatibility Conversion
    public class SignedPreKeyModel
    {
        [JsonPropertyName("keyPair")]
        public KeyPair KeyPair { get; set; }

        [JsonPropertyName("signature")]
        public byte[] Signature { get; set; }

        /// <summary>Baileys <c>SignedKeyPair.timestampS</c> (optional).</summary>
        public long? TimestampS { get; set; }

        [JsonPropertyName("keyId")]
        public ulong KeyId { get; set; }
    }



}
