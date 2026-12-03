using BaileysCSharp.Core.Utils;
using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    public class Session
    {
        public Session()
        {
            Chains = new Dictionary<string, Chain>();
        }
        [JsonPropertyName("registrationId")]
        public uint RegistrationId { get; set; }

        [JsonPropertyName("currentRatchet")]
        public CurrentRatchet CurrentRatchet { get; set; }

        [JsonPropertyName("indexInfo")]
        public IndexInfo IndexInfo { get; set; }

        [JsonPropertyName("_chains")]
        public Dictionary<string, Chain> Chains { get; set; }

        [JsonPropertyName("pendingPreKey")]
        public PendingPreKey PendingPreKey { get; set; }

        /// <summary>Deep copy of all mutable ratchet state (key byte arrays are never mutated in place, so they are shared).</summary>
        internal Session Clone()
        {
            var copy = new Session
            {
                RegistrationId = RegistrationId,
                CurrentRatchet = new CurrentRatchet
                {
                    EphemeralKeyPair = CurrentRatchet.EphemeralKeyPair,
                    LastRemoteEphemeralKey = CurrentRatchet.LastRemoteEphemeralKey,
                    PreviousCounter = CurrentRatchet.PreviousCounter,
                    RootKey = CurrentRatchet.RootKey
                },
                IndexInfo = new IndexInfo
                {
                    BaseKey = IndexInfo.BaseKey,
                    BaseKeyType = IndexInfo.BaseKeyType,
                    Closed = IndexInfo.Closed,
                    Used = IndexInfo.Used,
                    Created = IndexInfo.Created,
                    RemoteIdentityKey = IndexInfo.RemoteIdentityKey
                },
                PendingPreKey = PendingPreKey == null ? null : new PendingPreKey
                {
                    SignedKeyId = PendingPreKey.SignedKeyId,
                    PreKeyId = PendingPreKey.PreKeyId,
                    BaseKey = PendingPreKey.BaseKey
                }
            };
            foreach (var kvp in Chains)
            {
                copy.Chains[kvp.Key] = new Chain
                {
                    ChainType = kvp.Value.ChainType,
                    ChainKey = new ChainKey { Counter = kvp.Value.ChainKey.Counter, Key = kvp.Value.ChainKey.Key },
                    MessageKeys = new Dictionary<int, byte[]>(kvp.Value.MessageKeys)
                };
            }
            return copy;
        }

        /// <summary>Adds a chain; like libsignal's addChain it refuses to overwrite an existing chain.</summary>
        internal void AddChain(byte[] key, Chain chain)
        {
            var id = key.ToBase64();
            if (Chains.ContainsKey(id))
            {
                throw new SessionError("Overwrite attempt");
            }
            Chains[id] = chain;
        }

        internal void DeleteChain(byte[] remoteKey)
        {
            if (!Chains.Remove(remoteKey.ToBase64()))
            {
                throw new SessionError("Not Found");
            }
        }

        public Chain? GetChain(byte[] remoteKey)
        {
            if (Chains.TryGetValue(remoteKey.ToBase64(), out var value))
            {
                return value;
            }
            return null;
        }
    }
}
