using BaileysCSharp.Core.Signal.LibSignal;
using Google.Protobuf;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Utils.Extensions;
using static BaileysCSharp.Core.Utils.CryptoUtils;

namespace BaileysCSharp.Core.Signal
{
    /// <summary>
    /// Adapter between the libsignal-style session/group layer and the creds + <see cref="ISignalKeyStore"/>
    /// (Baileys <c>Signal/libsignal.ts</c> <c>SignalStorage</c>).
    /// </summary>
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
        public ISignalKeyStore Keys { get; set; }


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

        internal async Task<KeyPair?> LoadPreKeyAsync(uint preKeyId)
        {
            return await Keys.GetOneAsync(SignalKeyTypes.PreKey, preKeyId.ToString()).ConfigureAwait(false);
        }

        internal Task RemovePreKeyAsync(uint preKeyId)
        {
            return Keys.SetOneAsync(SignalKeyTypes.PreKey, preKeyId.ToString(), null).AsTask();
        }

        /// <summary>Stores the record as Baileys does: the UTF-8 JSON of the serialized record, as bytes.</summary>
        internal Task StoreSenderKeyAsync(string senderName, SenderKeyRecord senderMsg)
        {
            return Keys.SetOneAsync(SignalKeyTypes.SenderKey, senderName, senderMsg.SerializeToBytes()).AsTask();
        }

        internal async Task<SenderKeyRecord> LoadSenderKeyAsync(string senderName)
        {
            var bytes = await Keys.GetOneAsync(SignalKeyTypes.SenderKey, senderName).ConfigureAwait(false);
            return bytes == null ? new SenderKeyRecord() : SenderKeyRecord.Deserialize(bytes);
        }

        /// <summary>The stored record, or null when no sender key exists (unlike <see cref="LoadSenderKeyAsync"/>, which yields an empty record).</summary>
        internal async Task<SenderKeyRecord?> LoadSenderKeyIfExistsAsync(string senderName)
        {
            var bytes = await Keys.GetOneAsync(SignalKeyTypes.SenderKey, senderName).ConfigureAwait(false);
            return bytes == null ? null : SenderKeyRecord.Deserialize(bytes);
        }

        internal async Task<bool> HasSenderKeyAsync(string senderName)
        {
            return await Keys.GetOneAsync(SignalKeyTypes.SenderKey, senderName).ConfigureAwait(false) != null;
        }

        internal async Task<SessionRecord?> LoadSessionAsync(ProtocolAddress address)
        {
            return await Keys.GetOneAsync(SignalKeyTypes.Session, address.ToString()).ConfigureAwait(false);
        }

        internal Task StoreSessionAsync(ProtocolAddress address, SessionRecord record)
        {
            return Keys.SetOneAsync(SignalKeyTypes.Session, address.ToString(), record).AsTask();
        }

        internal uint GetOurRegistrationId()
        {
            return (uint)Creds.RegistrationId;
        }
    }
}
