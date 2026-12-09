using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Socket.Client;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Proto;
using System.Text;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// The server side of the WhatsApp Noise XX handshake over a <see cref="FakeTransport"/>, with a certificate chain that is
    /// signed by a generated root (give <see cref="Root"/> to <see cref="SocketConfig.NoiseCertificateRoot"/>). After the handshake it
    /// sends and decodes binary nodes like the real server, so a real socket can be driven end to end without a network.
    /// </summary>
    internal sealed class FakeWaServer
    {
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        private readonly FakeTransport transport;
        private readonly KeyPair rootKey = CryptoUtils.GenerateKeyPair();
        private readonly KeyPair intermediateKey = CryptoUtils.GenerateKeyPair();
        private readonly KeyPair staticKey = CryptoUtils.GenerateKeyPair();
        private readonly FrameDecoder decoder = new();
        private readonly List<BinaryNode> received = new();
        private int sentConsumed;
        private NoiseHandler? noise;

        public FakeWaServer(FakeTransport transport)
        {
            this.transport = transport;
        }

        public NoiseCertificateRoot Root => new() { PublicKey = rootKey.Public, Serial = 0 };
        public byte[] StaticPublicKey => staticKey.Public;

        public static (byte[] hash, byte[] salt, byte[] key) NewState()
        {
            var hash = Encoding.UTF8.GetBytes(BaileysCSharp.Core.WABinary.Constants.NoiseMode);
            return (hash, hash, hash);
        }

        public static byte[] Details(uint serial, uint issuerSerial, byte[] key) => new CertChain.Types.NoiseCertificate.Types.Details
        {
            Serial = serial,
            IssuerSerial = issuerSerial,
            Key = ByteString.CopyFrom(key),
            NotBefore = 0,
            NotAfter = 253402300799,
        }.ToByteArray();

        public static byte[] Sign(KeyPair signer, byte[] message) => Curve.CalculateSignature(signer.Private, message);

        /// <summary>A valid chain: root signs the intermediate, the intermediate signs the leaf whose key is the server static key.</summary>
        public byte[] BuildValidChain()
        {
            var intermediateDetails = Details(1, 0, intermediateKey.Public);
            var leafDetails = Details(2, 1, staticKey.Public);
            return new CertChain
            {
                Intermediate = new CertChain.Types.NoiseCertificate { Details = ByteString.CopyFrom(intermediateDetails), Signature = ByteString.CopyFrom(Sign(rootKey, intermediateDetails)) },
                Leaf = new CertChain.Types.NoiseCertificate { Details = ByteString.CopyFrom(leafDetails), Signature = ByteString.CopyFrom(Sign(intermediateKey, leafDetails)) },
            }.ToByteArray();
        }

        private static byte[] Iv(uint counter)
        {
            var iv = new byte[12];
            iv[8] = (byte)(counter >> 24);
            iv[9] = (byte)(counter >> 16);
            iv[10] = (byte)(counter >> 8);
            iv[11] = (byte)counter;
            return iv;
        }

        /// <summary>Waits for the client hello, answers with the server hello and waits for the client finish. Returns the decrypted client payload.</summary>
        public async Task<ClientPayload> HandshakeAsync(byte[]? chain = null, TimeSpan? timeout = null)
        {
            var wait = timeout ?? TimeSpan.FromSeconds(10);
            Assert.That(SpinWait.SpinUntil(() => !transport.Sent.IsEmpty, wait), Is.True, "client hello not sent");
            var hello = transport.Sent.ToArray()[0];
            // intro header (WA header) + 3 byte length + HandshakeMessage
            var introLength = BaileysCSharp.Core.WABinary.Constants.NOISE_WA_HEADER.Length;
            var clientHello = HandshakeMessage.Parser.ParseFrom(hello.AsSpan(introLength + 3).ToArray());
            var clientEphemeral = clientHello.ClientHello.Ephemeral.ToByteArray();

            var (hash, salt, key) = NewState();
            uint counter = 0;
            void Authenticate(byte[] data) => hash = CryptoUtils.Sha256(hash.Concat(data));
            byte[] Encrypt(byte[] plain)
            {
                var result = CryptoUtils.EncryptAESGCM(plain, key, Iv(counter), hash);
                counter++;
                Authenticate(result);
                return result;
            }
            byte[] Decrypt(byte[] cipher)
            {
                var result = CryptoUtils.DecryptAESGCM(cipher, key, Iv(counter), hash);
                counter++;
                Authenticate(cipher);
                return result;
            }
            void Mix(byte[] material)
            {
                var derived = CryptoUtils.HKDF(material, 64, salt, []);
                salt = derived.Take(32).ToArray();
                key = derived.Skip(32).ToArray();
                counter = 0;
            }

            Authenticate(BaileysCSharp.Core.WABinary.Constants.NOISE_WA_HEADER);
            Authenticate(clientEphemeral);

            var serverEphemeral = CryptoUtils.GenerateKeyPair();
            Authenticate(serverEphemeral.Public);
            Mix(CryptoUtils.SharedKey(serverEphemeral.Private, clientEphemeral));
            var encStatic = Encrypt(staticKey.Public);
            Mix(CryptoUtils.SharedKey(staticKey.Private, clientEphemeral));
            var encChain = Encrypt(chain ?? BuildValidChain());

            var serverHello = new HandshakeMessage
            {
                ServerHello = new HandshakeMessage.Types.ServerHello
                {
                    Ephemeral = ByteString.CopyFrom(serverEphemeral.Public),
                    Static = ByteString.CopyFrom(encStatic),
                    Payload = ByteString.CopyFrom(encChain),
                }
            };
            transport.Push(FakeTransport.Frame(serverHello.ToByteArray()));

            Assert.That(SpinWait.SpinUntil(() => transport.Sent.Count >= 2, wait), Is.True, "client finish not sent");
            var finishFrame = transport.Sent.ToArray()[1];
            sentConsumed = 2;
            var finish = HandshakeMessage.Parser.ParseFrom(finishFrame.AsSpan(3).ToArray()).ClientFinish;

            var clientStatic = Decrypt(finish.Static.ToByteArray());
            Mix(CryptoUtils.SharedKey(serverEphemeral.Private, clientStatic));
            var payload = ClientPayload.Parser.ParseFrom(Decrypt(finish.Payload.ToByteArray()));

            // transport keys: the client writes with the first half, reads with the second
            var transportKeys = CryptoUtils.HKDF([], 64, salt, []);
            noise = new NoiseHandler(CryptoUtils.GenerateKeyPair(), Quiet);
            noise.FinishInit();
            noise.EncKey = transportKeys.Skip(32).ToArray();
            noise.DecKey = transportKeys.Take(32).ToArray();
            noise.SetIntro = true;
            await Task.CompletedTask;
            return payload;
        }

        /// <summary>Sends a node to the client.</summary>
        public void Send(BinaryNode node)
        {
            transport.Push(noise!.EncodeFrame(BufferWriter.EncodeBinaryNode(node).ToByteArray()));
        }

        /// <summary>Pushes bytes that are a well formed frame but not decryptable (the client must end the connection).</summary>
        public void SendUndecryptableFrame() => transport.Push(FakeTransport.Frame(new byte[40]));

        private void Drain()
        {
            var sent = transport.Sent.ToArray();
            for (; sentConsumed < sent.Length; sentConsumed++)
            {
                decoder.Append(sent[sentConsumed]);
                while (decoder.TryReadFrame(out var frame))
                {
                    received.Add(noise!.DecodeFrameToNode(frame));
                }
            }
        }

        /// <summary>All nodes the client sent after the handshake, in order.</summary>
        public IReadOnlyList<BinaryNode> Received
        {
            get
            {
                lock (received) { Drain(); return received.ToList(); }
            }
        }

        /// <summary>Waits until a received node matches; returns it.</summary>
        public BinaryNode WaitFor(Func<BinaryNode, bool> match, string what, TimeSpan? timeout = null)
        {
            BinaryNode? found = null;
            Assert.That(SpinWait.SpinUntil(() => (found = Received.FirstOrDefault(match)) != null, timeout ?? TimeSpan.FromSeconds(10)), Is.True, $"timed out waiting for {what}");
            return found!;
        }

        public int Count(Func<BinaryNode, bool> match) => Received.Count(match);

        public static bool IsOfflineBatch(BinaryNode n) => n.tag == "ib" && n.content is BinaryNode[] { Length: > 0 } c && c[0].tag == "offline_batch";
    }
}
