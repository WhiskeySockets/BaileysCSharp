using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Signal.Group
{
    public class SenderSigningKeyStructure
    {
        [JsonPropertyName("public")]
        public byte[] Public { get; set; }
        [JsonPropertyName("private")]
        public byte[] Private { get; set; }
    }


}
