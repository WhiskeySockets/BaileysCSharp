using Google.Protobuf;
using Proto;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Types.Messages;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Signal
{
    public class SignalRepository : IDisposable
    {
        public void Dispose() {}
        public SignalStorage Storage { get; set; }
        public SignalRepository(AuthenticationState auth, ISignalKeySource? keySource = null, BaileysCSharp.Core.Logging.ILogger? logger = null)
        {
            Auth = auth;
            Storage = new SignalStorage(Auth, keySource) { Logger = logger };
        }
        public AuthenticationState Auth { get; }

        public byte[] DecryptGroupMessage(string group, string authorJid, byte[] content)
        {
            var senderName = JidToSignalSenderKeyName(group, authorJid);
            var session = new GroupCipher(Storage, senderName);
            return session.Decrypt(content);
        }

        public CipherMessage EncryptMessage(string jid, byte[] data)
        {
            var address = new ProtocolAddress(jid);
            var cipher = new SessionCipher(Storage, address);

            var enc = cipher.Encrypt(data);
            return new CipherMessage(enc.Type == 3 ? "pkmsg" : "msg", enc.Data);
        }

        public byte[] DecryptMessage(string user, string type, byte[] ciphertext)
        {
            var addr = new ProtocolAddress(user);
            var session = new SessionCipher(Storage, addr);
            byte[] result;
            if (type == "pkmsg")
            {
                result = session.DecryptPreKeyWhisperMessage(ciphertext);
            }
            else
            {
                result = session.DecryptWhisperMessage(ciphertext);
            }
            return result;
        }

        public void ProcessSenderKeyDistributionMessage(string author, Message.Types.SenderKeyDistributionMessage senderKeyDistributionMessage)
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
            builder.Process(senderName, senderMsg);
        }

        internal void InjectE2ESession(string jid, E2ESession session)
        {
            var addr = new ProtocolAddress(jid);
            var sessionBuilder = new SessionBuilder(Storage, addr);
            sessionBuilder.InitOutGoing(session);
        }

        public GroupCipherMessage EncryptGroupMessage(string group, string meId, byte[] bytes)
        {
            var senderName = JidToSignalSenderKeyName(group, meId);
            var builder = new GroupSessionBuilder(Storage);

            var senderKeyDistributionMessage = builder.Create(senderName);

            var session = new GroupCipher(Storage, senderName);
            var ciphertext = session.Encrypt(bytes);


            return new GroupCipherMessage()
            {
                CipherText = ciphertext,
                SenderKeyDistributionMessage = new byte[] { 51 }.Concat(senderKeyDistributionMessage.ToByteArray()).ToArray()
            };
        }
    }
}
