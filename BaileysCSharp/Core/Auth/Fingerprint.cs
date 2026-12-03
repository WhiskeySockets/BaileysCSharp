using Proto;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace BaileysCSharp.Core.Auth
{

    public class Fingerprint
    {
        public Fingerprint()
        {

        }
        public Fingerprint(Message.Types.AppStateSyncKeyFingerprint fingerprint)
        {
            RawId = fingerprint.RawId;
            CurrentIndex = fingerprint.CurrentIndex;
            DeviceIndexes = fingerprint.DeviceIndexes.ToList();
        }

        [JsonPropertyName("rawId")]
        public uint RawId { get; set; }

        [JsonPropertyName("currentIndex")]
        public uint CurrentIndex { get; set; }

        [JsonPropertyName("deviceIndexes")]
        public List<uint> DeviceIndexes { get; set; }
    }
}
