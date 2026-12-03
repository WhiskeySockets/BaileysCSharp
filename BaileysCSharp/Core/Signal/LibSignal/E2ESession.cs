namespace BaileysCSharp.Core.Signal.LibSignal
{
    public class E2ESession
    {
        public uint RegistrationId { get; set; }
        public byte[] IdentityKey { get; set; }
        public SignedPreKey SignedPreKey { get; set; }
        public PreKeyPair PreKey { get; set; }
    }
}
