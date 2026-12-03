using System.Text.Json;
using System.Text.Json.Serialization;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Types.Chats;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>
    /// Baileys <c>AuthenticationCreds</c> (<c>Types/Auth.ts</c>). Persisted as <c>creds.json</c> in the Baileys shape
    /// (see <see cref="AuthCredsSerializer"/>); reading also accepts the shape older versions of this library wrote.
    /// </summary>
    public partial class AuthenticationCreds
    {
        public AuthenticationCreds()
        {
            ProcessedHistoryMessages = new List<ProcessedHistoryMessage>();
        }

        [JsonPropertyName("me")]
        [JsonConverter(typeof(CredsContactConverter))]
        public ContactModel Me { get; set; }

        [JsonPropertyName("noiseKey")]
        public KeyPair NoiseKey { get; set; }

        [JsonPropertyName("pairingEphemeralKeyPair")]
        public KeyPair PairingEphemeralKeyPair { get; set; }

        [JsonPropertyName("signedIdentityKey")]
        public KeyPair SignedIdentityKey { get; set; }

        /// <summary>Persisted as Baileys' <c>{ keyPair: { private, public }, signature, keyId, timestampS? }</c>.</summary>
        [JsonPropertyName("signedPreKey")]
        [JsonConverter(typeof(SignedPreKeyConverter))]
        public SignedPreKey SignedPreKey { get; set; }

        [JsonPropertyName("registrationId")]
        public int RegistrationId { get; set; }

        [JsonPropertyName("advSecretKey")]
        public string AdvSecretKey { get; set; }

        [JsonPropertyName("processedHistoryMessages")]
        public List<ProcessedHistoryMessage> ProcessedHistoryMessages { get; set; }

        [JsonPropertyName("nextPreKeyId")]
        public int NextPreKeyId { get; set; }

        [JsonPropertyName("firstUnuploadedPreKeyId")]
        public int FirstUnuploadedPreKeyId { get; set; }

        [JsonPropertyName("accountSyncCounter")]
        public int AccountSyncCounter { get; set; }

        [JsonPropertyName("accountSettings")]
        public AccountSettings AccountSettings { get; set; }

        [JsonPropertyName("registered")]
        public bool Registered { get; set; }

        [JsonPropertyName("account")]
        public Account Account { get; set; }

        [JsonPropertyName("signalIdentities")]
        public SignalIdentity[] SignalIdentities { get; set; }

        [JsonPropertyName("platform")]
        public string Platform { get; set; }

        [JsonPropertyName("myAppStateKeyId")]
        public string MyAppStateKeyId { get; set; }

        /// <summary>Baileys <c>lastAccountSyncTimestamp</c> (seconds). Was <c>LastAccountTypeSync</c> in older versions of this library.</summary>
        [JsonPropertyName("lastAccountSyncTimestamp")]
        [JsonConverter(typeof(LenientUInt64Converter))]
        public ulong? LastAccountSyncTimestamp { get; set; }

        [JsonPropertyName("lastPropHash")]
        public string? LastPropHash { get; set; }

        [JsonPropertyName("routingInfo")]
        public byte[]? RoutingInfo { get; set; }

        /// <summary>Pairing code of a pairing-code login (Baileys <c>pairingCode</c>).</summary>
        [JsonPropertyName("pairingCode")]
        public string? PairingCode { get; set; }

        /// <summary>Baileys <c>additionalData</c>: any JSON value the application attached.</summary>
        [JsonPropertyName("additionalData")]
        public JsonElement? AdditionalData { get; set; }

        // ---- mobile-API fields: read for backwards compatibility, never written (not part of Baileys v7) ----

        [JsonPropertyName("deviceId")]
        public string? DeviceId { get; set; }

        [JsonPropertyName("phoneId")]
        public string? PhoneId { get; set; }

        [JsonPropertyName("identityId")]
        public byte[]? IdentityId { get; set; }

        [JsonPropertyName("backupToken")]
        public byte[]? BackupToken { get; set; }

        [JsonPropertyName("registration")]
        public Registration? Registration { get; set; }

        /// <summary>Old name of <see cref="LastAccountSyncTimestamp"/> (read only, never written).</summary>
        [JsonPropertyName("lastAccountTypeSync")]
        [JsonConverter(typeof(LenientUInt64Converter))]
        public ulong? LegacyLastAccountTypeSync
        {
            get => null;
            set { if (value != null) LastAccountSyncTimestamp ??= value; }
        }

        /// <summary>Unknown properties (for example fields added by newer Baileys versions) survive a load/save round trip.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        /// <summary>Writes the Baileys shape (see <see cref="AuthCredsSerializer"/>).</summary>
        public static string Serialize(AuthenticationCreds? creds) => AuthCredsSerializer.Serialize(creds);

        /// <summary>Reads the Baileys shape and the shape older versions of this library wrote.</summary>
        public static AuthenticationCreds? Deserialize(string json) => AuthCredsSerializer.Deserialize(json);
    }
}
