using BaileysCSharp.Core.Utils.Json;
using BaileysCSharp.Core.Signal.LibSignal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Signal.Group
{
    public class SenderKeyState
    {
        const int MAX_MESSAGE_KEYS = 2000;

        [JsonPropertyName("senderKeyId")]
        public uint SenderKeyId { get; set; }

        [JsonPropertyName("senderChainKey")]
        public SenderChainKeyStructure SenderChainKey { get; set; }

        [JsonPropertyName("senderSigningKey")]
        public SenderSigningKeyStructure SenderSigningKey { get; set; }


        [JsonPropertyName("senderMessage")]
        public List<SenderMessageKeyStructure> SenderMessages { get; set; }

        public SenderKeyState()
        {
            SenderMessages = new List<SenderMessageKeyStructure>();
        }

        public SenderKeyState(uint id, uint iteration, byte[] chainKey, KeyPair keyPair)
        {
            SenderKeyId = id;
            SenderChainKey = new SenderChainKeyStructure()
            {
                Iteration = iteration,
                Seed = chainKey
            };
            SenderSigningKey = new SenderSigningKeyStructure()
            {
                Private = keyPair.Private,
                Public = keyPair.Public,
            };
            SenderMessages = new List<SenderMessageKeyStructure>();
        }

        internal void AddSenderMessageKey(SenderMessageKey senderMessageKey)
        {
            var senderMessageKeyStructure = new SenderMessageKeyStructure(senderMessageKey.Iteration, senderMessageKey.Seed);
            SenderMessages.Add(senderMessageKeyStructure);
            if (SenderMessages.Count > MAX_MESSAGE_KEYS)
            {
                SenderMessages.RemoveAt(0);
            }
        }

        internal SenderChainKey GetSenderChainKey()
        {
            return new SenderChainKey(SenderChainKey.Iteration, SenderChainKey.Seed);
        }

        internal bool HasSenderMessageKey(uint iteration)
        {
            foreach (var senderMessageKey in SenderMessages)
            {
                if (senderMessageKey.Iteration == iteration)
                {
                    return true;
                }
            }
            return false;
        }

        internal SenderMessageKey? RemoveSenderMessageKey(uint iteration)
        {
            var index = SenderMessages.FindIndex(x => x.Iteration == iteration);
            if (index < 0)
                return null;
            var found = SenderMessages[index];
            SenderMessages.RemoveAt(index);
            return new SenderMessageKey(iteration, found.Seed);
        }

        internal string? Serialize()
        {
            return JsonSerializer.Serialize(this, JsonHelper.Options);
        }

        internal void SetSenderChainKey(SenderChainKey chainKey)
        {
            SenderChainKey = new SenderChainKeyStructure()
            {
                Iteration = chainKey.Iteration,
                Seed = chainKey.ChainKey
            };
        }

        public byte[] GetSigningKeyPrivate()
        {
            return SenderSigningKey.Private;
        }
        /// <summary>Signing public key in 33-byte (0x05 prefixed) form, adding the prefix to bare 32-byte keys.</summary>
        public byte[] GetSigningKeyPublic()
        {
            return Curve.PrefixKey(SenderSigningKey.Public);
        }
    }


}
