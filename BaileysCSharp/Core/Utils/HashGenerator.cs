using BaileysCSharp.Core.Auth;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Port of Baileys <c>makeLtHashGenerator</c>. Works on a copy of the initial index map; the caller's state is not mutated.</summary>
    public class HashGenerator
    {
        private readonly Dictionary<string, LTHashIndexValue> indexValueMap;

        public HashGenerator(LTHashState initialState)
        {
            InitialState = initialState;
            indexValueMap = new Dictionary<string, LTHashIndexValue>(initialState.IndexValueMap);
            addBuffs = new List<byte[]>();
            subBuffs = new List<byte[]>();
        }

        public LTHashState InitialState { get; }

        public List<byte[]> addBuffs { get; set; }
        public List<byte[]> subBuffs { get; set; }

        internal LTHashState Finish()
        {
            var LT_HASH_ANTI_TAMPERING = new HashAntiTampering("WhatsApp Patch Integrity");

            var result = LT_HASH_ANTI_TAMPERING.SubtractThenAdd(InitialState.Hash, addBuffs, subBuffs);

            return new LTHashState()
            {
                Hash = result,
                IndexValueMap = indexValueMap,
            };
        }

        internal void Mix(ByteString indexMac, byte[] valueMac, SyncdMutation.Types.SyncdOperation operation)
        {
            var indexMacBase64 = indexMac.ToBase64();

            byte[]? prevOp = indexValueMap.TryGetValue(indexMacBase64, out var prev) ? prev.ValueMac : null;

            if (operation == SyncdMutation.Types.SyncdOperation.Remove)
            {
                if (prevOp == null)
                {
                    // WA Web does not throw: the missing REMOVE yields an LTHash mismatch which the MAC validation layer handles
                    return;
                }

                indexValueMap.Remove(indexMacBase64);
            }
            else
            {
                addBuffs.Add(valueMac);
                indexValueMap[indexMacBase64] = new LTHashIndexValue { ValueMac = valueMac };
            }

            if (prevOp != null)
            {
                subBuffs.Add(prevOp);
            }
        }
    }
}
