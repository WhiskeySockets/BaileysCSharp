using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.Utils;
using Google.Protobuf;

namespace BaileysCSharp.Core.Signal.Group
{
    /// <summary>Port of Baileys Signal/Group/sender-key-message.ts.</summary>
    public class SenderKeyMessage : CipherTextMessage
    {
        public const int SIGNATURE_LENGTH = 64;

        private readonly byte[] _serialized;

        public SenderKeyMessage(uint keyId, uint iteration, byte[] ciphertext, byte[] signatureKey)
        {
            KeyId = keyId;
            Iteration = iteration;
            Ciphertext = ciphertext;
            SignatureKey = signatureKey;
            MessageVersion = CURRENT_VERSION;

            byte version = (byte)(((CURRENT_VERSION << 4) | CURRENT_VERSION) & 0xff);

            var message = new Proto.SenderKeyMessage()
            {
                Id = keyId,
                Ciphertext = ciphertext.ToByteString(),
                Iteration = iteration
            }.ToByteArray();

            var signedPart = new byte[1 + message.Length];
            signedPart[0] = version;
            message.CopyTo(signedPart, 1);
            var signature = Curve.CalculateSignature(signatureKey, signedPart);

            _serialized = new byte[signedPart.Length + signature.Length];
            signedPart.CopyTo(_serialized, 0);
            signature.CopyTo(_serialized, signedPart.Length);
        }

        public SenderKeyMessage(byte[] serialized)
        {
            if (serialized == null || serialized.Length < 1 + SIGNATURE_LENGTH)
            {
                throw new GroupCipherException("SenderKeyMessage too short");
            }
            var version = serialized[0];
            var message = serialized.AsSpan(1, serialized.Length - SIGNATURE_LENGTH - 1).ToArray();
            var signature = serialized.AsSpan(serialized.Length - SIGNATURE_LENGTH).ToArray();

            Proto.SenderKeyMessage senderKeyMessage;
            try
            {
                senderKeyMessage = Proto.SenderKeyMessage.Parser.ParseFrom(message);
            }
            catch (InvalidProtocolBufferException e)
            {
                throw new GroupCipherException("Invalid SenderKeyMessage: " + e.Message);
            }
            MessageVersion = (version & 0xff) >> 4;
            KeyId = senderKeyMessage.Id;
            Iteration = senderKeyMessage.Iteration;
            Ciphertext = senderKeyMessage.Ciphertext.ToByteArray();
            SignatureKey = signature;
            _serialized = serialized;
        }

        public int MessageVersion { get; }
        public uint KeyId { get; }
        public uint Iteration { get; }
        public byte[] Ciphertext { get; }
        /// <summary>For a parsed message this is the trailing signature; for a built message, the signing private key.</summary>
        public byte[] SignatureKey { get; }

        internal void VerifySignature(byte[] signatureKey)
        {
            var part1 = _serialized.AsSpan(0, _serialized.Length - SIGNATURE_LENGTH).ToArray();
            var part2 = _serialized.AsSpan(_serialized.Length - SIGNATURE_LENGTH).ToArray();
            bool valid;
            try
            {
                valid = Curve.VerifySignature(signatureKey, part1, part2);
            }
            catch (ArgumentException)
            {
                valid = false;
            }
            if (!valid)
            {
                throw new GroupCipherException("Invalid Signature");
            }
        }

        internal byte[] Serialize()
        {
            return _serialized;
        }
    }
}
