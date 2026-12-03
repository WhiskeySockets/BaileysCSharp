using BaileysCSharp.Core.Utils;

namespace BaileysCSharp.Core.Signal.Group
{
    /// <summary>Port of Baileys Signal/Group/group_cipher.ts; work per sender key is serialized.</summary>
    internal class GroupCipher
    {
        public GroupCipher(SignalStorage store, string senderName)
        {
            Store = store;
            SenderName = senderName;
        }

        public SignalStorage Store { get; }
        public string SenderName { get; }

        private T Queued<T>(Func<T> work) => Store.Queue.Run(GroupSessionBuilder.QueueKey(SenderName), work);

        public byte[] Decrypt(byte[] data)
        {
            return Queued(() =>
            {
                var record = Store.Keys.Get<SenderKeyRecord>(SenderName);
                if (record == null)
                {
                    throw new GroupCipherException("No SenderKeyRecord found for decryption");
                }
                var senderKeyMessage = new SenderKeyMessage(data);
                var senderKeyState = record.GetSenderStateKey(senderKeyMessage.KeyId);
                if (senderKeyState == null)
                {
                    throw new GroupCipherException("No session found to decrypt message");
                }

                senderKeyMessage.VerifySignature(senderKeyState.GetSigningKeyPublic());

                var senderKey = GetSenderKey(senderKeyState, senderKeyMessage.Iteration);
                var plainText = CryptoUtils.DecryptAesCbcWithIV(senderKeyMessage.Ciphertext, senderKey.CipherKey, senderKey.IV);

                Store.StoreSenderKey(SenderName, record);
                return plainText;
            });
        }

        internal byte[] Encrypt(byte[] paddedPlaintext)
        {
            return Queued(() =>
            {
                var record = Store.Keys.Get<SenderKeyRecord>(SenderName);
                if (record == null)
                {
                    throw new GroupCipherException("No SenderKeyRecord found for Encryption");
                }

                var senderKeyState = record.GetLatestSenderKeyState();
                if (senderKeyState == null)
                {
                    throw new GroupCipherException("No session found to encrypt message");
                }

                // Baileys' group_cipher.ts asks for `iteration === 0 ? 0 : iteration + 1`, which skips one chain
                // key (and parks it in the skipped-key list) per message. Signal's own sender-key cipher uses the
                // chain's current iteration; both are accepted by receivers, this one does not waste keys.
                var iteration = senderKeyState.GetSenderChainKey().Iteration;
                var senderKey = GetSenderKey(senderKeyState, iteration);

                var cipherText = CryptoUtils.EncryptAesCbc(paddedPlaintext, senderKey.CipherKey, senderKey.IV);
                var senderKeyMessage = new SenderKeyMessage(senderKeyState.SenderKeyId, senderKey.Iteration, cipherText, senderKeyState.GetSigningKeyPrivate());

                Store.StoreSenderKey(SenderName, record);
                return senderKeyMessage.Serialize();
            });
        }

        private static SenderMessageKey GetSenderKey(SenderKeyState senderKeyState, uint iteration)
        {
            var senderChainKey = senderKeyState.GetSenderChainKey();
            if (senderChainKey.Iteration > iteration)
            {
                if (senderKeyState.HasSenderMessageKey(iteration))
                {
                    var messageKey = senderKeyState.RemoveSenderMessageKey(iteration);
                    if (messageKey == null)
                    {
                        throw new GroupCipherException("No sender message key found for iteration");
                    }
                    return messageKey;
                }
                throw new GroupCipherException($"Received message with old counter: {senderChainKey.Iteration}, {iteration}");
            }

            if (iteration - senderChainKey.Iteration > 2000)
            {
                throw new GroupCipherException("Over 2000 messages into the future!");
            }
            while (senderChainKey.Iteration < iteration)
            {
                senderKeyState.AddSenderMessageKey(senderChainKey.GetSenderMessageKey());
                senderChainKey = senderChainKey.GetNext();
            }
            senderKeyState.SetSenderChainKey(senderChainKey.GetNext());
            return senderChainKey.GetSenderMessageKey();
        }
    }
}
