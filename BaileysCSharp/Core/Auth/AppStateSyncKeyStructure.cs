using Proto;
using BaileysCSharp.Core.Utils.Json;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace BaileysCSharp.Core.Auth
{
    [FolderPrefix("app-state-sync-key")]
    public class AppStateSyncKeyStructure
    {
        public AppStateSyncKeyStructure(Message.Types.AppStateSyncKeyData data)
        {
            KeyData = data.KeyData.ToByteArray();
            Timestamp = data.Timestamp;
            Fingerprint = new Fingerprint(data.Fingerprint);
        }

        public AppStateSyncKeyStructure()
        {

        }

        [JsonPropertyName("keyData")]
        public byte[] KeyData { get; set; }

        [JsonPropertyName("fingerprint")]
        public Fingerprint Fingerprint { get; set; }

        [JsonPropertyName("timestamp")]
        public long Timestamp { get; set; }
        internal string? Serialize()
        {
            return JsonSerializer.Serialize(this, JsonHelper.Options);
        }
    }
}
