namespace BaileysCSharp.Core.Signal.LibSignal
{
    /// <summary>
    /// Source of all fresh key material used by the signal layer (session base keys, ratchet keys,
    /// group sender keys). Production code uses <see cref="RandomSignalKeySource"/>; tests inject a
    /// scripted implementation to get deterministic vectors. There is no process-wide state.
    /// </summary>
    public interface ISignalKeySource
    {
        KeyPair GenerateKeyPair();
        byte[] GenerateSenderKey();
        uint GenerateSenderKeyId();
    }

    public sealed class RandomSignalKeySource : ISignalKeySource
    {
        public static readonly RandomSignalKeySource Instance = new();

        public KeyPair GenerateKeyPair() => Curve.GenerateKeyPair();
        public byte[] GenerateSenderKey() => KeyHelper.GenerateSenderKey();
        public uint GenerateSenderKeyId() => KeyHelper.GenerateSenderKeyId();
    }
}
