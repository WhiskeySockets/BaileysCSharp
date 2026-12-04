using Google.Protobuf;
using Proto;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Types.Messages;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Signal
{
    /// <summary>
    /// Socket-facing Signal operations (Baileys <c>makeLibSignalRepository</c>). Like Baileys, every encrypt/decrypt/session
    /// operation runs in a key-store transaction keyed by the peer jid (or the group), so the keys it touches are written
    /// together or not at all; inside an outer transaction (relayMessage) they join it.
    /// </summary>
    public class SignalRepository : IDisposable
    {
        public void Dispose() {}
        public SignalStorage Storage { get; set; }

        /// <param name="auth">Creds and key store. When the store has no transaction capability it is wrapped in a <see cref="TransactionalSignalKeyStore"/>.</param>
        public SignalRepository(AuthenticationState auth, ISignalKeySource? keySource = null, ILogger? logger = null)
        {
            Auth = auth;
            Keys = auth.Keys as ISignalKeyStoreWithTransaction
                   ?? new TransactionalSignalKeyStore(auth.Keys, logger ?? new DefaultLogger());
            Storage = new SignalStorage(new AuthenticationState { Creds = auth.Creds, Keys = Keys }, keySource) { Logger = logger };
        }
        public AuthenticationState Auth { get; }

        /// <summary>The (transaction capable) key store used by this repository.</summary>
        public ISignalKeyStoreWithTransaction Keys { get; }

        public Task<byte[]> DecryptGroupMessageAsync(string group, string authorJid, byte[] content)
        {
            var senderName = JidToSignalSenderKeyName(group, authorJid);
            var session = new GroupCipher(Storage, senderName);
            return Keys.TransactionAsync(() => session.DecryptAsync(content), group);
        }

        public Task<CipherMessage> EncryptMessageAsync(string jid, byte[] data)
        {
            var address = new ProtocolAddress(jid);
            var cipher = new SessionCipher(Storage, address);

            return Keys.TransactionAsync(async () =>
            {
                var enc = await cipher.EncryptAsync(data).ConfigureAwait(false);
                return new CipherMessage(enc.Type == 3 ? "pkmsg" : "msg", enc.Data);
            }, jid);
        }

        public Task<byte[]> DecryptMessageAsync(string user, string type, byte[] ciphertext)
        {
            var addr = new ProtocolAddress(user);
            var session = new SessionCipher(Storage, addr);
            return Keys.TransactionAsync(() => type == "pkmsg"
                ? session.DecryptPreKeyWhisperMessageAsync(ciphertext)
                : session.DecryptWhisperMessageAsync(ciphertext), user);
        }

        public Task ProcessSenderKeyDistributionMessageAsync(string author, Message.Types.SenderKeyDistributionMessage senderKeyDistributionMessage)
        {
            var builder = new GroupSessionBuilder(Storage);
            var senderName = JidToSignalSenderKeyName(senderKeyDistributionMessage.GroupId, author);
            var serialized = senderKeyDistributionMessage.AxolotlSenderKeyDistributionMessage.ToByteArray();
            if (serialized.Length < 2)
            {
                throw new GroupCipherException("SenderKeyDistributionMessage too short");
            }
            var senderMsg = Proto.SenderKeyDistributionMessage.Parser.ParseFrom(serialized.AsSpan(1).ToArray());
            // Storage.LoadSenderKey yields an empty record when none exists; an existing record is kept and the
            // distributed state is added to it (resetting it would drop the sender's earlier chain keys).
            return Keys.TransactionAsync(() => builder.ProcessAsync(senderName, senderMsg), senderKeyDistributionMessage.GroupId);
        }

        /// <summary>Baileys <c>getSessionInfo</c>: registration id and base key of the open session with <paramref name="jid"/>, null when there is none.</summary>
        public async Task<(uint RegistrationId, byte[] BaseKey)?> GetSessionInfoAsync(string jid)
        {
            var record = await Storage.LoadSessionAsync(new ProtocolAddress(jid)).ConfigureAwait(false);
            var open = record?.GetOpenSession();
            if (open?.IndexInfo?.BaseKey == null)
            {
                return null;
            }
            return (open.RegistrationId, open.IndexInfo.BaseKey);
        }

        /// <summary>Baileys <c>validateSession</c>: true when an open session with <paramref name="jid"/> exists.</summary>
        public async Task<bool> ValidateSessionAsync(string jid)
        {
            try
            {
                var record = await Storage.LoadSessionAsync(new ProtocolAddress(jid)).ConfigureAwait(false);
                return record?.GetOpenSession() != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Deletes the stored session with <paramref name="jid"/> so the next send/retry builds a fresh one.</summary>
        public Task DeleteSessionAsync(string jid)
        {
            return Keys.SetOneAsync(SignalKeyTypes.Session, new ProtocolAddress(jid).ToString(), null).AsTask();
        }

        internal Task InjectE2ESessionAsync(string jid, E2ESession session)
        {
            var addr = new ProtocolAddress(jid);
            var sessionBuilder = new SessionBuilder(Storage, addr);
            return Keys.TransactionAsync(() => sessionBuilder.InitOutGoingAsync(session), jid);
        }

        public Task<GroupCipherMessage> EncryptGroupMessageAsync(string group, string meId, byte[] bytes)
        {
            var senderName = JidToSignalSenderKeyName(group, meId);
            var builder = new GroupSessionBuilder(Storage);

            return Keys.TransactionAsync(async () =>
            {
                var senderKeyDistributionMessage = await builder.CreateAsync(senderName).ConfigureAwait(false);

                var session = new GroupCipher(Storage, senderName);
                var ciphertext = await session.EncryptAsync(bytes).ConfigureAwait(false);

                return new GroupCipherMessage()
                {
                    CipherText = ciphertext,
                    SenderKeyDistributionMessage = new byte[] { 51 }.Concat(senderKeyDistributionMessage.ToByteArray()).ToArray()
                };
            }, group);
        }
    }
}
