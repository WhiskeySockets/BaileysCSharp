using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.Signal.LibSignal;
using Google.Protobuf;
using Proto;
using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace BaileysCSharp.Core.Utils
{
    public class NoiseHandler : IDisposable
    {
        public void Dispose()
        {
            OnFrame = null;
        }

        public event EventHandler<BinaryNode> OnFrame;

        private readonly NoiseCertificateRoot? certificateRoot;

        /// <param name="certificateRoot">Root the server's certificate chain must lead back to; null trusts only WhatsApp's own root (Baileys <c>noiseCertificateRoot</c>).</param>
        public NoiseHandler(KeyPair ephemeralKeyPair, ILogger logger, byte[]? routingInfo = null, NoiseCertificateRoot? certificateRoot = null)
        {
            this.certificateRoot = certificateRoot;
            introHeader = BuildIntroHeader(routingInfo);
            EphemeralKeyPair = ephemeralKeyPair;
            Logger = logger;
            Initialize();
        }

        // Baileys noise-handler.ts: when routing info is known the first frame is prefixed with
        // "ED" 0x00 0x01 <len24> <routingInfo> followed by the usual WA noise header
        private readonly byte[] introHeader;
        private readonly Socket.Client.FrameDecoder legacyDecoder = new();

        internal static byte[] BuildIntroHeader(byte[]? routingInfo)
        {
            if (routingInfo == null || routingInfo.Length == 0)
            {
                return Constants.NOISE_WA_HEADER;
            }

            var header = new byte[7 + routingInfo.Length + Constants.NOISE_WA_HEADER.Length];
            header[0] = (byte)'E';
            header[1] = (byte)'D';
            header[2] = 0;
            header[3] = 1;
            NoiseFrame.WriteLength(routingInfo.Length, header.AsSpan(4));
            routingInfo.CopyTo(header, 7);
            Constants.NOISE_WA_HEADER.CopyTo(header, 7 + routingInfo.Length);
            return header;
        }

        internal int BufferedBytes => legacyDecoder.Buffered;
        public bool IsFinished { get; set; }
        public byte[] Hash { get; set; }
        public byte[] EncKey { get; set; }
        public byte[] DecKey { get; set; }
        public byte[] Salt { get; set; }

        uint readCounter;
        uint writeCounter;
        public bool SetIntro { get; set; }
        bool IsMobile { get; set; }
        public KeyPair EphemeralKeyPair { get; }
        public ILogger Logger { get; }

        private void Initialize()
        {
            byte[] data = Encoding.UTF8.GetBytes(Constants.NoiseMode);

            Hash = data.Length == 32 ? data : CryptoUtils.Sha256(data);
            Salt = Hash;
            EncKey = Hash;
            DecKey = Hash;
            readCounter = 0;
            writeCounter = 0;
            IsFinished = false;

            Authenticate(Constants.NOISE_WA_HEADER);
            Authenticate(EphemeralKeyPair.Public);
        }

        public byte[] Encrypt(byte[] plaintext)
        {
            var result = CryptoUtils.EncryptAESGCM(plaintext, EncKey, GenerateIV(writeCounter), Hash);
            writeCounter++;
            Authenticate(result);
            return result;
        }


        private void Authenticate(ByteString auth)
        {
            Authenticate(auth.ToByteArray());
        }

        private void Authenticate(byte[] buffer)
        {
            if (!IsFinished)
            {
                var concatenated = Hash.Concat(buffer);
                Hash = CryptoUtils.Sha256(Hash.Concat(buffer));
            }
        }

        private byte[] Decrypt(ByteString ciphertext)
        {
            return Decrypt(ciphertext.ToByteArray());
        }

        private byte[] Decrypt(byte[] ciphertext)
        {
            var iv = GenerateIV(IsFinished ? readCounter : writeCounter);
            var result = CryptoUtils.DecryptAESGCM(ciphertext, DecKey, iv, Hash);

            if (IsFinished)
            {
                readCounter++;
            }
            else
            {
                writeCounter++;
            }
            Authenticate(ciphertext);

            return result;
        }

        int salted = 0;

        private void MixIntoKey(byte[] bytes)
        {
            var writeRead = LocalHKDF(bytes);
            Salt = writeRead.write;
            EncKey = writeRead.read;
            DecKey = writeRead.read;
            readCounter = 0;
            writeCounter = 0;
        }
        public void FinishInit()
        {
            var writeRead = LocalHKDF(new byte[0]);
            EncKey = writeRead.write;
            DecKey = writeRead.read;
            Hash = new byte[0];
            readCounter = 0;
            writeCounter = 0;
            IsFinished = true;
        }

        public byte[] EncodeFrame(byte[] data)
        {
            if (IsFinished)
            {
                data = Encrypt(data);
            }

            var introSize = SetIntro ? 0 : introHeader.Length;
            byte[] buffer = new byte[introSize + 3 + data.Length];
            if (!SetIntro)
            {
                introHeader.CopyTo(buffer, 0);
                SetIntro = true;
            }

            NoiseFrame.WriteLength(data.Length, buffer.AsSpan(introSize));

            data.CopyTo(buffer, introSize + 3);

            return buffer;
        }

        public byte[] ProcessHandShake(HandshakeMessage result, KeyPair noiseKey)
        {
            Authenticate(result.ServerHello.Ephemeral);
            MixIntoKey(CryptoUtils.SharedKey(EphemeralKeyPair.Private, result.ServerHello.Ephemeral));

            var decStaticContent = Decrypt(result.ServerHello.Static);
            MixIntoKey(CryptoUtils.SharedKey(EphemeralKeyPair.Private, decStaticContent));

            var certDecoded = Decrypt(result.ServerHello.Payload);

            VerifyNoiseCertificateChain(certDecoded, decStaticContent, certificateRoot);

            var keyEnc = Encrypt(noiseKey.Public);
            MixIntoKey(CryptoUtils.SharedKey(noiseKey.Private.ToByteString(), result.ServerHello.Ephemeral));

            return keyEnc;
        }

        private static Boom InvalidCertificate(string message) => new(message, new BoomData(400));

        private sealed record CertificateDetails(uint Serial, uint IssuerSerial, byte[] Key, byte[] Details, byte[] Signature);

        private static CertificateDetails ParseNoiseCertificate(CertChain.Types.NoiseCertificate? cert, string name)
        {
            if (cert == null || cert.Details.IsEmpty || cert.Signature.IsEmpty)
            {
                throw InvalidCertificate($"invalid noise {name} certificate");
            }

            CertChain.Types.NoiseCertificate.Types.Details details;
            try
            {
                details = CertChain.Types.NoiseCertificate.Types.Details.Parser.ParseFrom(cert.Details);
            }
            catch (InvalidProtocolBufferException)
            {
                throw InvalidCertificate($"invalid noise {name} certificate");
            }

            if (!details.HasSerial)
            {
                throw InvalidCertificate($"noise {name} certificate is missing its serial");
            }
            if (!details.HasIssuerSerial)
            {
                throw InvalidCertificate($"noise {name} certificate is missing its issuer serial");
            }
            if (details.Key.IsEmpty)
            {
                throw InvalidCertificate($"noise {name} certificate is missing its key");
            }

            return new CertificateDetails(details.Serial, details.IssuerSerial, details.Key.ToByteArray(), cert.Details.ToByteArray(), cert.Signature.ToByteArray());
        }

        private static bool VerifyCertificateSignature(byte[] publicKey, byte[] message, byte[] signature)
        {
            try
            {
                return Signal.LibSignal.Curve.VerifySignature(publicKey, message, signature);
            }
            catch (Exception)
            {
                // malformed key or signature: not valid (Baileys Curve.verify)
                return false;
            }
        }

        /// <summary>
        /// Verifies the certificate chain the server sends in its Noise hello, the way WhatsApp Web does (WAVerifyChainCertificateWA6):
        /// the intermediate is issued (issuer serial) and signed by the pinned root, the leaf is issued and signed by the intermediate, and the
        /// leaf key is the server static key of this handshake. Throws a <see cref="Boom"/> with status 400 when a check fails.
        /// </summary>
        /// <param name="root">Null: WhatsApp's own root (<see cref="Constants.WA_CERT_DETAILS_PUBLIC_KEY"/>, serial 0).</param>
        internal static void VerifyNoiseCertificateChain(byte[] certChain, byte[] serverStaticKey, NoiseCertificateRoot? root = null)
        {
            var rootKey = root?.PublicKey ?? Constants.WA_CERT_DETAILS_PUBLIC_KEY;
            var rootSerial = root?.Serial ?? (uint)Constants.WA_CERT_DETAILS_SERIAL;

            CertChain decoded;
            try
            {
                decoded = CertChain.Parser.ParseFrom(certChain);
            }
            catch (InvalidProtocolBufferException)
            {
                throw InvalidCertificate("invalid noise certificate chain");
            }

            var intermediate = ParseNoiseCertificate(decoded.Intermediate, "intermediate");
            if (intermediate.IssuerSerial != rootSerial)
            {
                throw InvalidCertificate("noise intermediate certificate was not issued by the root");
            }
            if (!VerifyCertificateSignature(rootKey, intermediate.Details, intermediate.Signature))
            {
                throw InvalidCertificate("noise intermediate certificate signature invalid");
            }

            var leaf = ParseNoiseCertificate(decoded.Leaf, "leaf");
            if (leaf.IssuerSerial != intermediate.Serial)
            {
                throw InvalidCertificate("noise leaf certificate was not issued by the intermediate");
            }
            if (!VerifyCertificateSignature(intermediate.Key, leaf.Details, leaf.Signature))
            {
                throw InvalidCertificate("noise certificate signature invalid");
            }

            if (!leaf.Key.AsSpan().SequenceEqual(serverStaticKey))
            {
                throw InvalidCertificate("noise leaf certificate key does not match the server static key");
            }
        }

        private byte[] GenerateIV(uint writeCounter)
        {
            byte[] iv = new byte[12];
            var converted = BitConverter.GetBytes(writeCounter);
            converted = converted.Reverse().ToArray();
            converted.CopyTo(iv, 8);
            return iv;
        }

        /// <summary>
        /// Turns one raw frame payload (length prefix already removed) into a node. Before the handshake finished this is a
        /// synthetic "handshake" node carrying the raw bytes; afterwards the frame is decrypted and decoded.
        /// Throws when decryption or decoding fails: the caller must end the connection (Baileys: decodeFrame throws -> ws error -> end).
        /// Must be called strictly sequentially (the read counter is order dependent).
        /// </summary>
        public BinaryNode DecodeFrameToNode(byte[] frame)
        {
            if (!IsFinished)
            {
                return new BinaryNode()
                {
                    tag = "handshake",
                    attrs = new Dictionary<string, string>(),
                    content = frame,
                };
            }

            var decrypted = Decrypt(frame);
            return BufferReader.DecodeDecompressedBinaryNode(decrypted);
        }

        /// <summary>Legacy: decodes one frame and invokes <paramref name="action"/> inline; authentication failures are swallowed (the frame is dropped).</summary>
        public void DecodeFrameNew(byte[] newData, Action<BinaryNode> action)
        {
            BinaryNode message;
            try
            {
                message = DecodeFrameToNode(newData.ToArray());
            }
            catch (AuthenticationTagMismatchException)
            {
                return;
            }

            if (message.attrs.TryGetValue("id", out var id))
            {
                Logger.Trace(new { msg = id }, "recv frame");
            }
            else
            {
                Logger.Trace("recv frame");
            }

            action(message);
        }

        /// <summary>
        /// Legacy chunked decoder: accumulates arbitrary chunks, then decodes and hands every complete frame to
        /// <paramref name="action"/> synchronously and in order (no per-frame Task.Run). Production code uses the connection reader loop instead.
        /// </summary>
        public void DecodeFrame(byte[] newData, Action<BinaryNode> action)
        {
            legacyDecoder.Append(newData);
            Logger.Trace($"recv {newData.Length} bytes, total buffered {legacyDecoder.Buffered} bytes");

            while (legacyDecoder.TryReadFrame(out var frame))
            {
                BinaryNode message;
                try
                {
                    message = DecodeFrameToNode(frame);
                }
                catch (AuthenticationTagMismatchException)
                {
                    // frame dropped (legacy behaviour)
                    continue;
                }

                action(message);
            }
        }

        public (byte[] write, byte[] read) LocalHKDF(byte[] bytes)
        {
            var hkdf = CryptoUtils.HKDF(bytes, 64, Salt, Encoding.UTF8.GetBytes(""));
            return (hkdf.Take(32).ToArray(), hkdf.Skip(32).ToArray());
        }
    }
}
