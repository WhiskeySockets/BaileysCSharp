using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using Google.Protobuf;
using Proto;
using System.Text;

namespace BaileysCSharp.Core.Utils
{
    public class HashGenerator
    {
        public HashGenerator(LTHashState initialState)
        {
            InitialState = initialState;
            addBuffs = new List<byte[]>();
            subBuffs = new List<byte[]>();
        }

        public LTHashState InitialState { get; }

        public List<byte[]> addBuffs { get; set; }
        public List<byte[]> subBuffs { get; set; }

        internal LTHashState Finish()
        {
            var hashArrayBuffer = new byte[InitialState.Hash.Length];
            var LT_HASH_ANTI_TAMPERING = new HashAntiTampering("WhatsApp Patch Integrity");

            var result = LT_HASH_ANTI_TAMPERING.SubtractThenAdd(hashArrayBuffer, addBuffs, subBuffs);

            return new LTHashState()
            {
                Hash = result,
                IndexValueMap = InitialState.IndexValueMap,
            };
        }

        internal void Mix(ByteString indexMac, byte[] valueMac, SyncdMutation.Types.SyncdOperation operation)
        {
            var indexMacBase64 = indexMac.ToBase64();

            byte[]? prevOp = InitialState.IndexValueMap.TryGetValue(indexMacBase64, out var prev) ? prev.ValueMac : null;

            if (operation == SyncdMutation.Types.SyncdOperation.Remove)
            {
                if (prevOp == null)
                {
                    var data = new Dictionary<string, string>() { [indexMacBase64] = Encoding.UTF8.GetString(valueMac) };
                    throw new Boom("tried remove, but no previous op", new BoomData(data));
                }

                InitialState.IndexValueMap.Remove(indexMacBase64);
            }
            else
            {
                addBuffs.Add(valueMac);

                /*if (InitialState.IndexValueMap.ContainsKey(indexMacBase64))
                {

                }*/

                InitialState.IndexValueMap[indexMacBase64] = new LTHashIndexValue { ValueMac = valueMac };
            }

            if (prevOp != null)
            {
                subBuffs.Add(prevOp);
            }
        }
    }
}
