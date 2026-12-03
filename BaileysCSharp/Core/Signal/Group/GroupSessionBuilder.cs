using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using Proto;

namespace BaileysCSharp.Core.Signal.Group
{
    /// <summary>Port of Baileys Signal/Group/group-session-builder.ts.</summary>
    public class GroupSessionBuilder
    {
        public GroupSessionBuilder(SignalStorage store)
        {
            Store = store;
        }

        public SignalStorage Store { get; }

        internal static string QueueKey(string senderKeyName) => "sender-key:" + senderKeyName;

        public void Process(string senderKeyName, SenderKeyDistributionMessage message)
        {
            Store.Queue.Run(QueueKey(senderKeyName), () =>
            {
                var senderKeyRecord = Store.LoadSenderKey(senderKeyName);
                senderKeyRecord.AddSenderKeyState(message.Id, message.Iteration, message.ChainKey.ToByteArray(), message.SigningKey.ToByteArray());
                Store.StoreSenderKey(senderKeyName, senderKeyRecord);
            });
        }

        public SenderKeyDistributionMessage Create(string senderKeyName)
        {
            return Store.Queue.Run(QueueKey(senderKeyName), () =>
            {
                var senderKeyRecord = Store.LoadSenderKey(senderKeyName);
                if (senderKeyRecord.IsEmpty)
                {
                    var keyId = Store.KeySource.GenerateSenderKeyId();
                    var senderKey = Store.KeySource.GenerateSenderKey();
                    var signingKey = Store.KeySource.GenerateKeyPair();

                    senderKeyRecord.SetSenderKeyState(keyId, 0, senderKey, signingKey);
                    Store.StoreSenderKey(senderKeyName, senderKeyRecord);
                }
                var state = senderKeyRecord.GetLatestSenderKeyState()
                    ?? throw new GroupCipherException("No session state available");

                return new SenderKeyDistributionMessage()
                {
                    Id = state.SenderKeyId,
                    Iteration = state.SenderChainKey.Iteration,
                    ChainKey = state.SenderChainKey.Seed.ToByteString(),
                    SigningKey = state.GetSigningKeyPublic().ToByteString(),
                };
            });
        }
    }
}
