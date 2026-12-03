using System.Text;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using Google.Protobuf;
using Textsecure;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    /// <summary>
    /// Port of libsignal-node session_cipher.js. Every operation on an address runs through the
    /// per-address queue of <see cref="SignalStorage"/>, so concurrent callers are serialized.
    /// </summary>
    public class SessionCipher
    {
        private const int VERSION = 3;

        public SessionCipher(SignalStorage storage, ProtocolAddress address)
        {
            Storage = storage;
            Address = address;
        }

        public SignalStorage Storage { get; }
        public ProtocolAddress Address { get; }

        private Task<T> Queued<T>(Func<Task<T>> work) => Storage.Queue.RunAsync(Address.ToString(), work);

        public Task<SessionRecord?> GetRecordAsync()
        {
            return Storage.LoadSessionAsync(Address);
        }

        private Task StoreRecordAsync(SessionRecord record)
        {
            record.RemoveOldSessions();
            return Storage.StoreSessionAsync(Address, record);
        }

        public Task<bool> HasOpenSessionAsync()
        {
            return Queued(async () => (await GetRecordAsync().ConfigureAwait(false))?.HaveOpenSession() ?? false);
        }

        public Task CloseOpenSessionAsync()
        {
            return Queued<object?>(async () =>
            {
                var record = await GetRecordAsync().ConfigureAwait(false);
                var open = record?.GetOpenSession();
                if (record != null && open != null)
                {
                    record.CloseSession(open);
                    await StoreRecordAsync(record).ConfigureAwait(false);
                }
                return null;
            });
        }

        public Task<EncryptData> EncryptAsync(byte[] data)
        {
            var ourIdentityKey = Storage.GetOurIdentity();
            return Queued(async () =>
            {
                var record = await GetRecordAsync().ConfigureAwait(false);
                if (record == null)
                {
                    throw new SessionError("No sessions");
                }

                var session = record.GetOpenSession();
                if (session == null)
                {
                    throw new SessionError("No open session");
                }

                var remoteIdentityKey = session.IndexInfo.RemoteIdentityKey;
                if (!Storage.IsTrustedIdentity(Address.ToString(), remoteIdentityKey.ToByteString()))
                {
                    throw new UntrustedIdentityKeyError(Address.ToString(), remoteIdentityKey.ToByteString());
                }

                var chain = session.GetChain(session.CurrentRatchet.EphemeralKeyPair.Public);
                if (chain == null)
                {
                    throw new SessionError("No chain for current ratchet");
                }
                if (chain.ChainType == ChainType.RECEIVING)
                {
                    throw new SessionError("Tried to encrypt on a receiving chain");
                }

                FillMessageKeys(chain, (long)chain.ChainKey.Counter + 1);
                var keys = CryptoUtils.DeriveSecrets(chain.MessageKeys[chain.ChainKey.Counter], new byte[32], Encoding.UTF8.GetBytes("WhisperMessageKeys"));
                chain.MessageKeys.Remove(chain.ChainKey.Counter);

                var msg = new WhisperMessage
                {
                    EphemeralKey = session.CurrentRatchet.EphemeralKeyPair.Public.ToByteString(),
                    Counter = (uint)chain.ChainKey.Counter,
                    PreviousCounter = (uint)session.CurrentRatchet.PreviousCounter,
                    Ciphertext = CryptoUtils.EncryptAesCbcWithIV(data, keys[0], keys[2].Slice(0, 16)).ToByteString()
                };

                var msgBuf = msg.ToByteArray();
                var macInput = new byte[msgBuf.Length + (33 * 2) + 1];
                macInput.Set(ourIdentityKey.Public);
                macInput.Set(session.IndexInfo.RemoteIdentityKey, 33);
                macInput[33 * 2] = EncodeTupleByte(VERSION, VERSION);
                macInput.Set(msgBuf, (33 * 2) + 1);
                var mac = CryptoUtils.CalculateMAC(keys[1], macInput);
                var result = new byte[msgBuf.Length + 9];
                result[0] = EncodeTupleByte(VERSION, VERSION);
                result.Set(msgBuf, 1);
                result.Set(mac.Slice(0, 8), msgBuf.Length + 1);
                await StoreRecordAsync(record).ConfigureAwait(false);

                int type;
                byte[] body;
                if (session.PendingPreKey != null)
                {
                    type = 3;
                    var preKeyMsg = new PreKeyWhisperMessage()
                    {
                        IdentityKey = ourIdentityKey.Public.ToByteString(),
                        RegistrationId = Storage.GetOurRegistrationId(),
                        BaseKey = session.PendingPreKey.BaseKey.ToByteString(),
                        SignedPreKeyId = session.PendingPreKey.SignedKeyId,
                        Message = result.ToByteString()
                    };
                    if (session.PendingPreKey.PreKeyId > 0)
                    {
                        preKeyMsg.PreKeyId = session.PendingPreKey.PreKeyId;
                    }
                    body = new byte[] { EncodeTupleByte(VERSION, VERSION) }.Concat(preKeyMsg.ToByteArray()).ToArray();
                }
                else
                {
                    type = 1;
                    body = result;
                }
                return new EncryptData()
                {
                    Type = type,
                    Data = body,
                    RegistrationId = session.RegistrationId
                };
            });
        }

        public async Task<byte[]> DecryptPreKeyWhisperMessageAsync(byte[] data)
        {
            if (data.Length < 2)
            {
                throw new SessionError("PreKeyWhisperMessage too short");
            }
            var versions = DecodeTupleByte(data[0]);
            if (versions[1] > 3 || versions[0] < 3)
            {  // min version > 3 or max version < 3
                throw new SessionError("Incompatible version number on PreKeyWhisperMessage");
            }

            return await Queued(async () =>
            {
                var record = await GetRecordAsync().ConfigureAwait(false);

                var preKeyProto = PreKeyWhisperMessage.Parser.ParseFrom(data.Slice(1));

                if (record == null)
                {
                    if (preKeyProto.RegistrationId == 0)
                    {
                        throw new SessionError("No registrationId");
                    }
                    record = new SessionRecord();
                }

                var builder = new SessionBuilder(Storage, Address);
                var preKeyId = await builder.InitIncomingAsync(record, preKeyProto).ConfigureAwait(false);
                var session = record.GetSession(preKeyProto.BaseKey.ToBase64());
                var plaintext = DoDecryptWhisperMessage(preKeyProto.Message.ToByteArray(), session);
                await StoreRecordAsync(record).ConfigureAwait(false);
                if (preKeyId > 0)
                {
                    await Storage.RemovePreKeyAsync(preKeyId).ConfigureAwait(false);
                }
                return plaintext;
            });
        }

        public Task<byte[]> DecryptWhisperMessageAsync(byte[] data)
        {
            return Queued(async () =>
            {
                var record = await GetRecordAsync().ConfigureAwait(false);
                if (record == null)
                {
                    throw new SessionError("No session record");
                }
                var result = DecryptWithSessions(data, record.GetSessions());
                var remoteIdentityKey = result.Session.IndexInfo.RemoteIdentityKey;
                if (!Storage.IsTrustedIdentity(Address.ToString(), remoteIdentityKey.ToByteString()))
                {
                    throw new UntrustedIdentityKeyError(Address.ToString(), remoteIdentityKey.ToByteString());
                }

                // The attempt ran on a copy; only the matching session's advanced state is kept.
                record.SetSession(result.Session);
                // A closed session can legitimately decrypt a message while a backlog is processed.
                await StoreRecordAsync(record).ConfigureAwait(false);
                return result.PlainText;
            });
        }

        private SessionDecryptResult DecryptWithSessions(byte[] data, List<Session> sessions)
        {
            // Iterate through the sessions, attempting to decrypt using each one.
            // Stop and return the result if we get a valid result.
            if (sessions.Count == 0)
            {
                throw new SessionError("No sessions available");
            }
            var errors = new List<Exception>();
            foreach (var original in sessions)
            {
                // libsignal-node mutates the session while trying it, so a failed attempt corrupts the
                // ratchet of a session that was merely not the right one. Work on a copy instead.
                var session = original.Clone();
                try
                {
                    var plaintext = DoDecryptWhisperMessage(data, session);
                    session.IndexInfo.Used = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    return new SessionDecryptResult()
                    {
                        PlainText = plaintext,
                        Session = session
                    };
                }
                catch (Exception e)
                {
                    errors.Add(e);
                }
            }
            throw new SessionError("No matching sessions found for message", new AggregateException(errors));
        }

        private byte[] DoDecryptWhisperMessage(byte[] messageBuffer, Session? session)
        {
            if (session == null)
            {
                throw new SessionError("session required");
            }
            if (messageBuffer.Length < 1 + 8)
            {
                throw new SessionError("WhisperMessage too short");
            }
            var versions = DecodeTupleByte(messageBuffer[0]);
            if (versions[1] > 3 || versions[0] < 3)
            {
                throw new SessionError("Incompatible version number on WhisperMessage");
            }

            var messageProto = messageBuffer.AsSpan(1, messageBuffer.Length - 1 - 8).ToArray();
            var message = WhisperMessage.Parser.ParseFrom(messageProto);

            MaybeStepRatchet(session, message.EphemeralKey, message.PreviousCounter);

            var chain = session.GetChain(message.EphemeralKey.ToByteArray());
            if (chain == null)
            {
                throw new SessionError("No chain for message ephemeral key");
            }
            if (chain.ChainType == ChainType.SENDING)
            {
                throw new SessionError("Tried to decrypt on a sending chain");
            }
            FillMessageKeys(chain, message.Counter);
            if (message.Counter > int.MaxValue || !chain.MessageKeys.TryGetValue((int)message.Counter, out var messageKey))
            {
                // Most likely the message was already decrypted and we are trying to process
                // twice.  This can happen if the user restarts before the server gets an ACK.
                throw new MessageCounterError("Key used already or never filled");
            }

            chain.MessageKeys.Remove((int)message.Counter);
            var keys = CryptoUtils.DeriveSecrets(messageKey, new byte[32], Encoding.UTF8.GetBytes("WhisperMessageKeys"));

            var ourIdentityKey = Storage.GetOurIdentity();
            var macInput = new byte[messageProto.Length + 33 * 2 + 1];
            macInput.Set(session.IndexInfo.RemoteIdentityKey);
            macInput.Set(ourIdentityKey.Public, 33);
            macInput[33 * 2] = EncodeTupleByte(VERSION, VERSION);
            macInput.Set(messageProto, (33 * 2) + 1);

            // This is where we most likely fail if the session is not a match.
            // Don't misinterpret this as corruption.
            if (!CryptoUtils.VerifyMac(macInput, keys[1], messageBuffer.AsSpan(messageBuffer.Length - 8).ToArray(), 8))
            {
                throw new SessionError("Bad MAC");
            }

            var plaintext = CryptoUtils.DecryptAesCbcWithIV(message.Ciphertext.ToByteArray(), keys[0], keys[2].Slice(0, 16));
            session.PendingPreKey = null;
            return plaintext;
        }

        private void MaybeStepRatchet(Session session, ByteString remoteKey, long previousCounter)
        {
            var remote = remoteKey.ToByteArray();
            if (session.GetChain(remote) != null)
            {
                return;
            }
            var ratchet = session.CurrentRatchet;
            var previousRatchet = session.GetChain(ratchet.LastRemoteEphemeralKey);
            if (previousRatchet != null)
            {
                FillMessageKeys(previousRatchet, previousCounter);
                previousRatchet.ChainKey.Key = null; // Close
            }
            CalculateRatchet(session, remote, false);

            // Now swap the ephemeral key and calculate the new sending chain
            var prevCounter = session.GetChain(ratchet.EphemeralKeyPair.Public);
            if (prevCounter != null)
            {
                ratchet.PreviousCounter = prevCounter.ChainKey.Counter;
                session.DeleteChain(ratchet.EphemeralKeyPair.Public);
            }
            ratchet.EphemeralKeyPair = Storage.KeySource.GenerateKeyPair();
            CalculateRatchet(session, remote, true);
            ratchet.LastRemoteEphemeralKey = remote;
        }

        private static void CalculateRatchet(Session session, byte[] remoteKey, bool sending)
        {
            var ratchet = session.CurrentRatchet;
            var sharedSecret = Curve.CalculateAgreement(remoteKey, ratchet.EphemeralKeyPair.Private);
            var masterKey = CryptoUtils.DeriveSecrets(sharedSecret, ratchet.RootKey, Encoding.UTF8.GetBytes("WhisperRatchet"), 2);

            var chainKey = sending ? ratchet.EphemeralKeyPair.Public : remoteKey;
            session.AddChain(chainKey, new Chain()
            {
                MessageKeys = new Dictionary<int, byte[]>(),
                ChainKey = new ChainKey()
                {
                    Counter = -1,
                    Key = masterKey[1],
                },
                ChainType = sending ? ChainType.SENDING : ChainType.RECEIVING
            });
            ratchet.RootKey = masterKey[0];
        }

        private static void FillMessageKeys(Chain chain, long counter)
        {
            if (chain.ChainKey.Counter >= counter)
                return;

            if (counter - chain.ChainKey.Counter > 2000)
            {
                throw new SessionError("Over 2000 messages into the future!");
            }
            if (chain.ChainKey.Key == null)
            {
                throw new SessionError("Chain closed");
            }
            while (chain.ChainKey.Counter < counter)
            {
                var key = chain.ChainKey.Key;
                chain.MessageKeys[chain.ChainKey.Counter + 1] = CryptoUtils.CalculateMAC(key, [1]);
                chain.ChainKey.Key = CryptoUtils.CalculateMAC(key, [2]);
                chain.ChainKey.Counter += 1;
            }
        }

        private static byte EncodeTupleByte(int number1, int number2)
        {
            if (number1 > 15 || number2 > 15)
            {
                throw new SessionError("Numbers must be 4 bits or less");
            }
            return (byte)(number1 << 4 | number2);
        }

        private static int[] DecodeTupleByte(byte buff)
        {
            return [buff >> 4, buff & 0xf];
        }
    }
}
