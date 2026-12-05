using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Proto;
using System.Text;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.JidUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Media re-upload request (Baileys <c>messages-media.ts</c> 913-1006): <c>encryptMediaRetryRequest</c>, <c>decodeMediaRetryNode</c>,
    /// <c>decryptMediaRetryData</c>.
    /// </summary>
    public static class MediaRetryUtil
    {
        private static byte[] GetMediaRetryKey(byte[] mediaKey)
            => CryptoUtils.HKDF(mediaKey, 32, [], Encoding.UTF8.GetBytes("WhatsApp Media Retry Notification"));

        /// <summary>The <c>receipt</c> that asks the phone to re-upload the media of a message and return the new direct path.</summary>
        public static BinaryNode EncryptMediaRetryRequest(MessageKey key, byte[] mediaKey, string meId, byte[]? iv = null)
        {
            var receipt = new ServerErrorReceipt { StanzaId = key.Id };
            iv ??= System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
            var ciphertext = CryptoUtils.EncryptAESGCM(receipt.ToByteArray(), GetMediaRetryKey(mediaKey), iv, Encoding.UTF8.GetBytes(key.Id));

            var rmr = new BinaryNode("rmr");
            rmr.attrs["jid"] = key.RemoteJid;
            rmr.attrs["from_me"] = key.FromMe ? "true" : "false";
            if (!string.IsNullOrEmpty(key.Participant))
            {
                rmr.attrs["participant"] = key.Participant;
            }

            return new BinaryNode("receipt")
            {
                attrs =
                {
                    { "id", key.Id },
                    { "to", JidNormalizedUser(meId) },
                    { "type", "server-error" },
                },
                content = new BinaryNode[]
                {
                    // "this encrypt node is actually pretty useless, the media is returned even without it; kept for parity with WA Web"
                    new BinaryNode("encrypt")
                    {
                        content = new BinaryNode[]
                        {
                            new BinaryNode("enc_p", ciphertext),
                            new BinaryNode("enc_iv", iv),
                        }
                    },
                    rmr,
                }
            };
        }

        /// <summary>Baileys <c>decodeMediaRetryNode</c>: the <c>mediaretry</c> notification as a media-update event.</summary>
        public static RetryNode DecodeMediaRetryNode(BinaryNode node)
        {
            var rmrNode = GetBinaryNodeChild(node, "rmr");
            var @event = new RetryNode
            {
                Key = new MessageKey
                {
                    Id = node.getattr("id") ?? "",
                    RemoteJid = rmrNode?.getattr("jid") ?? "",
                    FromMe = rmrNode?.getattr("from_me") == "true",
                }
            };
            var participant = rmrNode?.getattr("participant");
            if (!string.IsNullOrEmpty(participant))
            {
                @event.Key.Participant = participant;
            }

            var errorNode = GetBinaryNodeChild(node, "error");
            if (errorNode != null)
            {
                var errorCode = errorNode.attrs["code"];
                @event.Error = new Boom($"Failed to re-upload media ({errorCode})", new BoomData(MediaMessageUtil.GetStatusCodeForMediaRetry(errorCode), errorNode.attrs));
            }
            else
            {
                var encryptedInfoNode = GetBinaryNodeChild(node, "encrypt");
                var ciphertext = encryptedInfoNode == null ? null : GetBinaryNodeChildBuffer(encryptedInfoNode, "enc_p");
                var iv = encryptedInfoNode == null ? null : GetBinaryNodeChildBuffer(encryptedInfoNode, "enc_iv");

                if (ciphertext != null && iv != null)
                {
                    @event.Media = new RetryMedia { CipherText = ciphertext, IV = iv };
                }
                else
                {
                    @event.Error = new Boom("Failed to re-upload media (missing ciphertext)", new BoomData(404));
                }
            }

            return @event;
        }

        /// <summary>A media message found by <see cref="AssertMediaContent"/>: its key and a setter for the re-uploaded location.</summary>
        public sealed class MediaContentRef
        {
            public required byte[] MediaKey { get; init; }
            public required Action<string, string> SetDirectPath { get; init; }
        }

        /// <summary>Baileys <c>assertMediaContent</c>: the (possibly wrapped) media message of <paramref name="content"/>; throws a 400 <see cref="Boom"/> otherwise.</summary>
        public static MediaContentRef AssertMediaContent(Message? content)
        {
            var normalized = MessageUtil.NormalizeMessageContent(content);
            if (normalized?.ImageMessage is { } i)
                return Make(i.MediaKey, (d, u) => { i.DirectPath = d; i.Url = u; });
            if (normalized?.VideoMessage is { } v)
                return Make(v.MediaKey, (d, u) => { v.DirectPath = d; v.Url = u; });
            if (normalized?.AudioMessage is { } a)
                return Make(a.MediaKey, (d, u) => { a.DirectPath = d; a.Url = u; });
            if (normalized?.DocumentMessage is { } doc)
                return Make(doc.MediaKey, (d, u) => { doc.DirectPath = d; doc.Url = u; });
            if (normalized?.StickerMessage is { } s)
                return Make(s.MediaKey, (d, u) => { s.DirectPath = d; s.Url = u; });
            throw new Boom("given message is not a media message", new BoomData(400));

            static MediaContentRef Make(Google.Protobuf.ByteString key, Action<string, string> set)
            {
                if (key == null || key.IsEmpty)
                {
                    throw new Boom("given message is not a media message", new BoomData(400));
                }
                return new MediaContentRef { MediaKey = key.ToByteArray(), SetDirectPath = set };
            }
        }

        /// <summary>Baileys <c>decryptMediaRetryData</c>.</summary>
        public static MediaRetryNotification DecryptMediaRetryData(byte[] ciphertext, byte[] iv, byte[] mediaKey, string msgId)
        {
            var plaintext = CryptoUtils.DecryptAESGCM(ciphertext, GetMediaRetryKey(mediaKey), iv, Encoding.UTF8.GetBytes(msgId));
            return MediaRetryNotification.Parser.ParseFrom(plaintext);
        }
    }
}
