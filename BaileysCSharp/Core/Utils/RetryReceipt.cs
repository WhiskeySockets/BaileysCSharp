using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Builds the <c>retry</c> receipt sent when a message could not be decrypted (Baileys <c>sendRetryRequest</c>, messages-recv.ts).</summary>
    public static class RetryReceipt
    {
        /// <summary>
        /// The receipt without a key bundle: <c>to = from</c>, optional <c>recipient</c>/<c>participant</c>, a <c>retry</c> child
        /// (<c>count</c>, <c>id</c>, <c>t</c>, <c>v=1</c>, <c>error=0</c>) and the <c>registration</c> id (4 bytes big endian). <paramref name="receiptClass"/> (<c>status</c>) sets the receipt class.
        /// </summary>
        public static BinaryNode Build(BinaryNode node, int retryCount, int registrationId, string? receiptClass = null)
        {
            var msgId = node.attrs["id"];
            var receipt = new BinaryNode("receipt")
            {
                attrs =
                {
                    { "id", msgId },
                    { "type", "retry" },
                    { "to", node.attrs["from"] },
                },
                content = new BinaryNode[]
                {
                    new BinaryNode("retry")
                    {
                        attrs =
                        {
                            { "count", retryCount.ToString() },
                            { "id", msgId },
                            { "t", node.attrs.TryGetValue("t", out var t) ? t : "" },
                            { "v", "1" },
                            { "error", "0" },
                        },
                    },
                    new BinaryNode("registration") { content = registrationId.EncodeBigEndian() },
                }
            };

            // the retry of a status carries class="status" (Baileys: fullMessage.statusKind)
            if (!string.IsNullOrEmpty(receiptClass))
            {
                receipt.attrs["class"] = receiptClass;
            }
            if (node.attrs.TryGetValue("recipient", out var recipient) && !string.IsNullOrEmpty(recipient))
            {
                receipt.attrs["recipient"] = recipient;
            }
            if (node.attrs.TryGetValue("participant", out var participant) && !string.IsNullOrEmpty(participant))
            {
                receipt.attrs["participant"] = participant;
            }
            return receipt;
        }

        /// <summary>Appends the <c>keys</c> child: type, identity (our signed identity public key), one pre-key, the signed pre-key and the device identity.</summary>
        public static void AddKeys(BinaryNode receipt, byte[] identityPublicKey, KeyValuePair<string, KeyPair> preKey, SignedPreKey signedPreKey, byte[] deviceIdentity)
        {
            var content = ((BinaryNode[])receipt.content).ToList();
            content.Add(new BinaryNode("keys")
            {
                content = new BinaryNode[]
                {
                    new BinaryNode("type", Constants.KEY_BUNDLE_TYPE),
                    new BinaryNode("identity", identityPublicKey),
                    ValidateConnectionUtil.XmppPreKey(preKey.Value, preKey.Key),
                    ValidateConnectionUtil.XmppSignedPreKey(signedPreKey),
                    new BinaryNode("device-identity", deviceIdentity),
                }
            });
            receipt.content = content.ToArray();
        }
    }
}
