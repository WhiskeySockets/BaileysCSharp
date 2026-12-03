using BaileysCSharp.Core.Signal.LibSignal;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    public class PreKeySet
    {
        public Dictionary<uint, KeyPair> NewPreKeys { get; set; }
        public uint LastPreKeyId { get; set; }
        public uint[] PreKeyRange { get; set; }
    }
}
