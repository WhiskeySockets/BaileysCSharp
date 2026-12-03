using System.Text.Json;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils.Json;

namespace BaileysCSharp.Core.Signal.Group
{
    [FolderPrefix("sender-key")]
    public class SenderKeyRecord
    {
        private const int MAX_STATES = 5;

        public List<SenderKeyState> SenderKeys { get; set; }

        public SenderKeyRecord()
        {
            SenderKeys = new List<SenderKeyState>();
        }

        public bool IsEmpty
        {
            get
            {
                return SenderKeys.Count == 0;
            }
        }

        /// <summary>The most recently added state (used for sending), or null when empty.</summary>
        public SenderKeyState? GetLatestSenderKeyState()
        {
            return SenderKeys.Count > 0 ? SenderKeys[SenderKeys.Count - 1] : null;
        }

        /// <summary>The state with exactly this key id (used for receiving), or null.</summary>
        public SenderKeyState? GetSenderStateKey(uint keyId)
        {
            return SenderKeys.FirstOrDefault(x => x.SenderKeyId == keyId);
        }

        internal string? Serialize()
        {
            return JsonSerializer.Serialize(SenderKeys, JsonHelper.Options);
        }

        internal void AddSenderKeyState(uint id, uint iteration, byte[] chainKey, byte[] signatureKey)
        {
            SenderKeys.Add(new SenderKeyState()
            {
                SenderKeyId = id,
                SenderChainKey = new SenderChainKeyStructure()
                {
                    Iteration = iteration,
                    Seed = chainKey
                },
                SenderSigningKey = new SenderSigningKeyStructure()
                {
                    Public = signatureKey
                }
            });
            if (SenderKeys.Count > MAX_STATES)
            {
                SenderKeys.RemoveAt(0);
            }
        }

        internal void SetSenderKeyState(uint id, uint iteration, byte[] chainKey, KeyPair keyPair)
        {
            SenderKeys = [new SenderKeyState(id, iteration, chainKey, keyPair)];
        }
    }
}
