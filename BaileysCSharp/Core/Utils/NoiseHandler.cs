using BaileysCSharp.Core.Logging;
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

        public NoiseHandler(KeyPair ephemeralKeyPair, DefaultLogger logger, byte[]? routingInfo = null)
        {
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
        public DefaultLogger Logger { get; }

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

            if (IsMobile)
            {

            }
            else
            {
                var certIntermediate = CertChain.Parser.ParseFrom(certDecoded);
                var issuerSerial = CertChain.Types.NoiseCertificate.Types.Details.Parser.ParseFrom(certIntermediate.Intermediate.Details);
                if (issuerSerial.IssuerSerial != Constants.WA_CERT_DETAILS_SERIAL)
                {
                    throw new Exception("certification match failed");
                }
            }

            var keyEnc = Encrypt(noiseKey.Public);
            MixIntoKey(CryptoUtils.SharedKey(noiseKey.Private.ToByteString(), result.ServerHello.Ephemeral));

            return keyEnc;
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
