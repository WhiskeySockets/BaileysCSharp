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

        public Task ProcessAsync(string senderKeyName, SenderKeyDistributionMessage message)
        {
            return Store.Queue.RunAsync(QueueKey(senderKeyName), async () =>
            {
                var senderKeyRecord = await Store.LoadSenderKeyAsync(senderKeyName).ConfigureAwait(false);
                senderKeyRecord.AddSenderKeyState(message.Id, message.Iteration, message.ChainKey.ToByteArray(), message.SigningKey.ToByteArray());
                await Store.StoreSenderKeyAsync(senderKeyName, senderKeyRecord).ConfigureAwait(false);
            });
        }

        public Task<SenderKeyDistributionMessage> CreateAsync(string senderKeyName)
        {
            return Store.Queue.RunAsync(QueueKey(senderKeyName), async () =>
            {
                var senderKeyRecord = await Store.LoadSenderKeyAsync(senderKeyName).ConfigureAwait(false);
                if (senderKeyRecord.IsEmpty)
                {
                    var keyId = Store.KeySource.GenerateSenderKeyId();
                    var senderKey = Store.KeySource.GenerateSenderKey();
                    var signingKey = Store.KeySource.GenerateKeyPair();

                    senderKeyRecord.SetSenderKeyState(keyId, 0, senderKey, signingKey);
                    await Store.StoreSenderKeyAsync(senderKeyName, senderKeyRecord).ConfigureAwait(false);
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
