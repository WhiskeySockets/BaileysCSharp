using BaileysCSharp.Core.Signal.LibSignal;
using Google.Protobuf;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Utils.Extensions;
using static BaileysCSharp.Core.Utils.CryptoUtils;

namespace BaileysCSharp.Core.Signal
{
    public class SignalStorage
    {
        public SignalStorage(AuthenticationState auth, ISignalKeySource? keySource = null)
        {
            Creds = auth.Creds;
            Keys = auth.Keys;
            KeySource = keySource ?? RandomSignalKeySource.Instance;
        }

        /// <summary>Optional logger used by the session layer for non-fatal protocol warnings.</summary>
        public ILogger? Logger { get; set; }

        /// <summary>Source of fresh keys (random by default; replace in tests for deterministic vectors).</summary>
        public ISignalKeySource KeySource { get; set; }

        /// <summary>Per-address / per-sender-key serialization of session and group operations.</summary>
        public AddressQueue Queue { get; } = new AddressQueue();

        public AuthenticationCreds Creds { get; set; }
        public SignalKeyStore Keys { get; set; }


        public bool IsTrustedIdentity(string fqAddr, ByteString identityKey)
        {
            return true;
        }


        internal KeyPair LoadSignedPreKey(uint signedPreKeyId)
        {
            return Creds.SignedPreKey;
        }

        internal KeyPair GetOurIdentity()
        {
            return new KeyPair()
            {
                Private = Creds.SignedIdentityKey.Private,
                Public = GenerateSignalPubKey(Creds.SignedIdentityKey.Public),
            };
        }

        internal KeyPair LoadPreKey(uint preKeyId)
        {
            var result = Keys.Get<PreKeyPair>(preKeyId.ToString());
            if (result == null)
                return null;
            return result;
        }

        internal void RemovePreKey(uint preKeyId)
        {
            Keys.Set<PreKeyPair>(preKeyId.ToString(), null);
        }

        internal void StoreSenderKey(string senderName, SenderKeyRecord senderMsg)
        {
            Keys.Set(senderName, senderMsg);
            //SenderKeys.StoreSenderKey(senderName, senderMsg);
        }

        internal SenderKeyRecord LoadSenderKey(string senderName)
        {
            return Keys.Get<SenderKeyRecord>(senderName) ?? new SenderKeyRecord();
        }

        internal bool HasSenderKey(string senderName)
        {
            return Keys.Get<SenderKeyRecord>(senderName) != null;
        }

        internal SessionRecord? LoadSession(ProtocolAddress address)
        {
            return Keys.Get<SessionRecord>(address.ToString());
        }

        internal void StoreSession(ProtocolAddress address, SessionRecord record)
        {
            Keys.Set(address.ToString(), record);
        }

        internal uint GetOurRegistrationId()
        {
            return (uint)Creds.RegistrationId;
        }
    }
}
