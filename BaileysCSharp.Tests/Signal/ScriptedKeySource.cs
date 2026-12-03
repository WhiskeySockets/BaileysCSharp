using BaileysCSharp.Core.Signal.LibSignal;

namespace BaileysCSharp.Tests.Signal
{
    /// <summary>
    /// Deterministic <see cref="ISignalKeySource"/> for tests: hands out queued values in order and
    /// falls back to random generation once a queue is empty.
    /// </summary>
    public class ScriptedKeySource : ISignalKeySource
    {
        private readonly Queue<KeyPair> keyPairs = new();
        private readonly Queue<byte[]> senderKeys = new();
        private readonly Queue<uint> senderKeyIds = new();

        public ScriptedKeySource WithKeyPair(KeyPair pair) { keyPairs.Enqueue(pair); return this; }
        public ScriptedKeySource WithSenderKey(byte[] key) { senderKeys.Enqueue(key); return this; }
        public ScriptedKeySource WithSenderKeyId(uint id) { senderKeyIds.Enqueue(id); return this; }

        public KeyPair GenerateKeyPair() => keyPairs.Count > 0 ? keyPairs.Dequeue() : Curve.GenerateKeyPair();
        public byte[] GenerateSenderKey() => senderKeys.Count > 0 ? senderKeys.Dequeue() : KeyHelper.GenerateSenderKey();
        public uint GenerateSenderKeyId() => senderKeyIds.Count > 0 ? senderKeyIds.Dequeue() : KeyHelper.GenerateSenderKeyId();
    }
}
