using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests.Signal
{
    /// <summary>In-memory identity + key store + SignalStorage for one side of a conversation.</summary>
    internal class Party
    {
        public AuthenticationState Auth = null!;
        public SignalStorage Storage = null!;
        public PreKeyPair PreKey = null!;

        public static Party Create(ISignalKeySource? keySource = null)
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            var keys = new InMemorySignalKeyStore();
            var auth = new AuthenticationState { Creds = creds, Keys = keys };
            var preKey = new PreKeyPair(1, Curve.GenerateKeyPair());
            keys.SetOneAsync(SignalKeyTypes.PreKey, "1", preKey).AsTask().GetAwaiter().GetResult();
            return new Party { Auth = auth, Storage = new SignalStorage(auth, keySource), PreKey = preKey };
        }

        public E2ESession Bundle(bool includePreKey = true)
        {
            var creds = Auth.Creds;
            return new E2ESession
            {
                RegistrationId = (uint)creds.RegistrationId,
                IdentityKey = CryptoUtils.GenerateSignalPubKey(creds.SignedIdentityKey.Public),
                SignedPreKey = new SignedPreKey
                {
                    KeyId = creds.SignedPreKey.KeyId,
                    Public = CryptoUtils.GenerateSignalPubKey(creds.SignedPreKey.Public),
                    Signature = creds.SignedPreKey.Signature
                },
                PreKey = includePreKey ? new PreKeyPair { KeyId = PreKey.KeyId, Public = PreKey.Public } : null!
            };
        }
    }
}
