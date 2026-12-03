using System.Diagnostics;
using System.Text;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using Google.Protobuf;
using Textsecure;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    /// <summary>Port of libsignal-node session_builder.js.</summary>
    public class SessionBuilder
    {
        private readonly ILogger? _logger;

        public SessionBuilder(SignalStorage storage, ProtocolAddress address, ILogger? logger = null)
        {
            Storage = storage;
            Address = address;
            _logger = logger ?? storage.Logger;
        }

        public SignalStorage Storage { get; }
        public ProtocolAddress Address { get; }

        public Task<SessionRecord> InitOutGoingAsync(E2ESession device)
        {
            var fqAddr = Address.ToString();
            return Storage.Queue.RunAsync(fqAddr, async () =>
            {
                if (!Storage.IsTrustedIdentity(fqAddr, device.IdentityKey.ToByteString()))
                {
                    throw new UntrustedIdentityKeyError(fqAddr, device.IdentityKey.ToByteString());
                }

                // Deviation from libsignal-node (which throws): a bad signature is only logged, the session is still built.
                try
                {
                    if (!Curve.VerifySignature(device.IdentityKey, device.SignedPreKey.Public, device.SignedPreKey.Signature))
                    {
                        _logger?.Warn($"invalid signed pre-key signature for {fqAddr}; continuing");
                    }
                }
                catch (ArgumentException e)
                {
                    _logger?.Warn($"could not verify signed pre-key signature for {fqAddr} ({e.Message}); continuing");
                }

                var baseKey = Storage.KeySource.GenerateKeyPair();

                var devicePreKey = device.PreKey != null && device.PreKey.Public != null ? device.PreKey.Public : null;
                var session = InitSession(true, baseKey, null, device.IdentityKey,
                    devicePreKey, device.SignedPreKey.Public,
                    device.RegistrationId);

                session.PendingPreKey = new PendingPreKey()
                {
                    SignedKeyId = device.SignedPreKey.KeyId,
                    BaseKey = baseKey.Public,
                };
                if (device.PreKey != null)
                {
                    session.PendingPreKey.PreKeyId = device.PreKey.KeyId;
                }

                var record = await Storage.LoadSessionAsync(Address).ConfigureAwait(false);
                if (record == null)
                {
                    record = new SessionRecord();
                }
                else
                {
                    var openSession = record.GetOpenSession();
                    if (openSession != null)
                    {
                        Debug.WriteLine("Closing stale open session for new outgoing prekey bundle");
                        record.CloseSession(openSession);
                    }
                }

                record.SetSession(session);
                await Storage.StoreSessionAsync(Address, record).ConfigureAwait(false);
                return record;
            });
        }

        /// <summary>Not queued itself: it runs inside <see cref="SessionCipher.DecryptPreKeyWhisperMessage"/>, which holds the address queue.</summary>
        public async Task<uint> InitIncomingAsync(SessionRecord record, PreKeyWhisperMessage message)
        {
            var fqAddr = Address.ToString();
            if (!Storage.IsTrustedIdentity(fqAddr, message.IdentityKey))
            {
                throw new UntrustedIdentityKeyError(fqAddr, message.IdentityKey);
            }
            var session = record.GetSession(message.BaseKey.ToBase64());
            if (session != null)
            {
                // This just means we haven't replied.
                return 0;
            }
            var preKeyPair = await Storage.LoadPreKeyAsync(message.PreKeyId).ConfigureAwait(false);

            if (message.HasPreKeyId && message.PreKeyId != 0 && preKeyPair == null)
            {
                throw new PreKeyError("Invalid PreKey ID");
            }

            var signedPreKeyPair = Storage.LoadSignedPreKey(message.SignedPreKeyId);

            if (signedPreKeyPair == null)
            {
                throw new PreKeyError("Missing SignedPreKey");
            }

            var existingOpenSession = record.GetOpenSession();
            if (existingOpenSession != null)
            {
                Debug.WriteLine("Closing open session in favor of incoming prekey bundle");
                record.CloseSession(existingOpenSession);
            }

            record.SetSession(InitSession(false, preKeyPair, signedPreKeyPair,
                message.IdentityKey.ToByteArray(), message.BaseKey.ToByteArray(),
                null, message.RegistrationId));

            return message.PreKeyId;
        }

        private Session InitSession(bool isInitiator, KeyPair? ourEphemeralKey, KeyPair? ourSignedKey, byte[] theirIdentityPubKey, byte[]? theirEphemeralPubKey, byte[]? theirSignedPubKey, uint registrationId)
        {
            if (isInitiator)
            {
                if (ourSignedKey != null)
                {
                    throw new SignalError("Invalid call to initSession");
                }
                ourSignedKey = ourEphemeralKey;
            }
            else
            {
                if (theirSignedPubKey != null)
                {
                    throw new SignalError("Invalid call to initSession");
                }
                theirSignedPubKey = theirEphemeralPubKey;
            }

            byte[] sharedSecret;
            if (ourEphemeralKey == null || theirEphemeralPubKey == null)
            {
                sharedSecret = new byte[32 * 4];
            }
            else
            {
                sharedSecret = new byte[32 * 5];
            }
            for (var i = 0; i < 32; i++)
            {
                sharedSecret[i] = 0xff;
            }

            var ourIdentityKey = Storage.GetOurIdentity();
            var a1 = Curve.CalculateAgreement(theirSignedPubKey!, ourIdentityKey.Private);
            var a2 = Curve.CalculateAgreement(theirIdentityPubKey, ourSignedKey!.Private);
            var a3 = Curve.CalculateAgreement(theirSignedPubKey!, ourSignedKey.Private);

            if (isInitiator)
            {
                sharedSecret.Set(a1, 32);
                sharedSecret.Set(a2, 32 * 2);
            }
            else
            {
                sharedSecret.Set(a1, 32 * 2);
                sharedSecret.Set(a2, 32);
            }
            sharedSecret.Set(a3, 32 * 3);
            if (ourEphemeralKey != null && theirEphemeralPubKey != null)
            {
                var a4 = Curve.CalculateAgreement(theirEphemeralPubKey, ourEphemeralKey.Private);
                sharedSecret.Set(a4, 32 * 4);
            }

            byte[][] masterKey = CryptoUtils.DeriveSecrets(sharedSecret, new byte[32], Encoding.UTF8.GetBytes("WhisperText"));

            var session = new Session();
            session.RegistrationId = registrationId;

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            session.CurrentRatchet = new CurrentRatchet()
            {
                RootKey = masterKey[0],
                EphemeralKeyPair = isInitiator ? Storage.KeySource.GenerateKeyPair() : ourSignedKey,
                LastRemoteEphemeralKey = theirSignedPubKey!,
                PreviousCounter = 0
            };
            session.IndexInfo = new IndexInfo()
            {
                Created = now,
                Used = now,
                RemoteIdentityKey = theirIdentityPubKey,
                BaseKey = isInitiator ? ourEphemeralKey!.Public : theirEphemeralPubKey!,
                BaseKeyType = isInitiator ? BaseKeyType.OURS : BaseKeyType.THEIRS,
                Closed = -1
            };

            if (isInitiator)
            {
                // If we're initiating we go ahead and set our first sending ephemeral key now,
                // otherwise we figure it out when we first maybeStepRatchet with the remote's
                // ephemeral key
                CalculateSendingRatchet(session, theirSignedPubKey!);
            }

            return session;
        }

        private static void CalculateSendingRatchet(Session session, byte[] remoteKey)
        {
            var ratchet = session.CurrentRatchet;
            var sharedSecret = Curve.CalculateAgreement(remoteKey, ratchet.EphemeralKeyPair.Private);
            var masterKey = CryptoUtils.DeriveSecrets(sharedSecret, ratchet.RootKey, Encoding.UTF8.GetBytes("WhisperRatchet"));
            session.AddChain(ratchet.EphemeralKeyPair.Public, new Chain()
            {
                MessageKeys = new Dictionary<int, byte[]>(),
                ChainKey = new ChainKey()
                {
                    Counter = -1,
                    Key = masterKey[1],
                },
                ChainType = ChainType.SENDING
            });
            ratchet.RootKey = masterKey[0];
        }
    }
}
