using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Noise
{
    /// <summary>
    /// NoiseHandler framing and transport encryption (no network). Each test owns its handlers, so all are parallel-safe.
    /// Ported in spirit from Baileys __tests__/Utils/noise-handler.test.ts (multiple frames per buffer, split frames,
    /// counter-dependent ciphertext) plus the 24-bit length cases (>= 64 KB frames).
    /// </summary>
    public class NoiseHandlerTests
    {
        private static NoiseHandler NewHandler(Core.Signal.LibSignal.KeyPair? keyPair = null)
            => new(keyPair ?? CryptoUtils.GenerateKeyPair(), new DefaultLogger { Level = LogLevel.Fatal });

        /// <summary>Two finished handlers wired so that what A encrypts, B can decrypt.</summary>
        private static (NoiseHandler a, NoiseHandler b) EncryptedPair()
        {
            var keyPair = CryptoUtils.GenerateKeyPair();
            var a = NewHandler(keyPair);
            var b = NewHandler(keyPair);
            a.FinishInit();
            b.FinishInit();
            b.DecKey = a.EncKey;
            b.EncKey = a.DecKey;
            a.SetIntro = true;
            b.SetIntro = true;
            return (a, b);
        }

        private static byte[] RawFrame(byte[] payload)
        {
            var frame = new byte[3 + payload.Length];
            NoiseFrame.WriteLength(payload.Length, frame);
            payload.CopyTo(frame, 3);
            return frame;
        }

        private static List<BinaryNode> Collect(ConcurrentQueue<BinaryNode> queue, int expected)
        {
            // DecodeFrame hands frames to the callback through Task.Run, so wait for delivery.
            Assert.That(SpinWait.SpinUntil(() => queue.Count >= expected, TimeSpan.FromSeconds(10)), Is.True,
                $"expected {expected} frames, got {queue.Count}");
            return queue.ToList();
        }

        // ---------------------------------------------------------------- initial state

        [Test]
        public void InitialHash_FollowsTheNoiseHandshakePattern()
        {
            var keyPair = CryptoUtils.GenerateKeyPair();
            var handler = NewHandler(keyPair);

            // h = "Noise_XX_25519_AESGCM_SHA256\0\0\0\0" (exactly 32 bytes, used as is)
            // h = SHA256(h || WA header); h = SHA256(h || ephemeral public key)
            var h = Utf8(Constants.NoiseMode);
            Assert.That(h, Has.Length.EqualTo(32));
            h = SHA256.HashData(h.Concat(Constants.NOISE_WA_HEADER).ToArray());
            h = SHA256.HashData(h.Concat(keyPair.Public).ToArray());

            Assert.That(handler.Hash, Is.EqualTo(h));
            Assert.That(handler.IsFinished, Is.False);
        }

        // ---------------------------------------------------------------- encoding

        [Test]
        public void EncodeFrame_FirstFrameCarriesWaHeader_LaterFramesDoNot()
        {
            var handler = NewHandler();
            var first = handler.EncodeFrame([1, 2, 3]);
            var second = handler.EncodeFrame([4, 5]);

            Assert.That(first, Is.EqualTo(Hex("57 41 06 02 000003 010203")));
            Assert.That(second, Is.EqualTo(Hex("000002 0405")));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(255)]
        [TestCase(256)]
        [TestCase(65535)]
        [TestCase(65536)]
        [TestCase(70_000)]
        [TestCase(1 << 20)]
        [TestCase((1 << 20) + 3)]
        public void EncodeFrame_Unencrypted_PrefixesBigEndianLength(int length)
        {
            var handler = NewHandler();
            handler.SetIntro = true;
            var payload = Pattern(length, seed: 7);

            var frame = handler.EncodeFrame(payload);

            Assert.That(frame, Has.Length.EqualTo(3 + length));
            Assert.That(NoiseFrame.ReadLength(frame), Is.EqualTo(length));
            Assert.That(frame[3..], Is.EqualTo(payload));
        }

        [Test]
        public void EncodeFrame_PayloadTooLargeForThreeBytes_Throws()
        {
            var handler = NewHandler();
            handler.SetIntro = true;
            Assert.That(() => { handler.EncodeFrame(new byte[0x1000000]); }, Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        // ---------------------------------------------------------------- decoding (unencrypted / handshake phase)

        [Test]
        public void DecodeFrame_MultipleFramesInOneBuffer()
        {
            var handler = NewHandler();
            var queue = new ConcurrentQueue<BinaryNode>();
            var p1 = new byte[] { 1, 2, 3, 4, 5 };
            var p2 = new byte[] { 6, 7, 8, 9, 10 };

            handler.DecodeFrame(RawFrame(p1).Concat(RawFrame(p2)).ToArray(), queue.Enqueue);

            var frames = Collect(queue, 2).Select(f => (byte[])f.content!).ToList();
            Assert.That(frames, Has.Count.EqualTo(2));
            // delivery goes through Task.Run, so order is not part of the contract
            Assert.That(frames, Is.EquivalentTo(new[] { p1, p2 }).Using<byte[]>((x, y) => x.SequenceEqual(y)));
            Assert.That(handler.InBytes, Is.Empty);
        }

        [Test]
        public void DecodeFrame_FrameSplitAcrossCalls_WaitsForTheRest()
        {
            var handler = NewHandler();
            var queue = new ConcurrentQueue<BinaryNode>();
            var payload = Enumerable.Range(1, 10).Select(i => (byte)i).ToArray();
            var frame = RawFrame(payload);

            handler.DecodeFrame(frame[..5], queue.Enqueue);
            Assert.That(queue, Is.Empty);
            Assert.That(handler.InBytes, Has.Length.EqualTo(5));

            handler.DecodeFrame(frame[5..], queue.Enqueue);
            Assert.That(Collect(queue, 1)[0].content, Is.EqualTo(payload));
        }

        [Test]
        public void DecodeFrame_ByteByByte_ReassemblesFrame()
        {
            var handler = NewHandler();
            var queue = new ConcurrentQueue<BinaryNode>();
            var payload = Pattern(300, 3);
            foreach (var b in RawFrame(payload))
                handler.DecodeFrame([b], queue.Enqueue);

            var frames = Collect(queue, 1);
            Assert.That(frames, Has.Count.EqualTo(1));
            Assert.That(frames[0].content, Is.EqualTo(payload));
        }

        [TestCase(255)]
        [TestCase(256)]
        [TestCase(65535)]
        [TestCase(65536)]
        [TestCase(200_000)]
        public void DecodeFrame_LargeFrames_UseTheFull24BitLength(int length)
        {
            // Regression: the old reader ignored the high length byte, so frames >= 64 KB were mis-framed.
            var handler = NewHandler();
            var queue = new ConcurrentQueue<BinaryNode>();
            var payload = Pattern(length, length);

            // deliver in uneven chunks, like a socket would
            var frame = RawFrame(payload);
            for (var offset = 0; offset < frame.Length; offset += 40_000)
                handler.DecodeFrame(frame[offset..Math.Min(frame.Length, offset + 40_000)], queue.Enqueue);

            var frames = Collect(queue, 1);
            Assert.That(frames, Has.Count.EqualTo(1));
            Assert.That(frames[0].content, Is.EqualTo(payload));
            Assert.That(handler.InBytes, Is.Empty);
        }

        [Test]
        public void EncodeThenDecode_Unencrypted_RoundTrip()
        {
            var sender = NewHandler();
            var receiver = NewHandler();
            var queue = new ConcurrentQueue<BinaryNode>();
            var payload = Pattern(70_000, 11);

            var wire = sender.EncodeFrame(payload)[Constants.NOISE_WA_HEADER.Length..]; // receiver never sees the intro
            receiver.DecodeFrame(wire, queue.Enqueue);

            Assert.That(Collect(queue, 1)[0].content, Is.EqualTo(payload));
        }

        // ---------------------------------------------------------------- transport encryption

        [Test]
        public void EncryptedFrame_HasLengthPrefixAndGcmTag()
        {
            var (a, _) = EncryptedPair();
            var plaintext = Pattern(100, 5);

            var frame = a.EncodeFrame(plaintext);

            Assert.That(NoiseFrame.ReadLength(frame), Is.EqualTo(100 + 16));
            Assert.That(frame, Has.Length.EqualTo(3 + 100 + 16));
        }

        [Test]
        public void EncryptedFrame_SamePlaintextTwice_GivesDifferentCiphertext()
        {
            var (a, _) = EncryptedPair();
            var plaintext = Pattern(64, 5);
            var first = a.EncodeFrame(plaintext);
            var second = a.EncodeFrame(plaintext);
            Assert.That(first, Is.Not.EqualTo(second), "the IV counter must advance");
        }

        [Test]
        public void EncryptedFrames_RoundTripThroughDecodeFrameNew_AcrossManyCounters()
        {
            var (a, b) = EncryptedPair();
            var received = new List<BinaryNode>();

            for (var i = 0; i < 20; i++)
            {
                var node = new BinaryNode("message") { attrs = { ["id"] = $"{1000 + i}" }, content = Pattern(10 + i, i) };
                var frame = a.EncodeFrame(BufferWriter.EncodeBinaryNode(node).ToByteArray());
                b.DecodeFrameNew(frame[3..], received.Add);
            }

            Assert.That(received, Has.Count.EqualTo(20));
            for (var i = 0; i < 20; i++)
            {
                Assert.That(received[i].tag, Is.EqualTo("message"));
                Assert.That(received[i].attrs["id"], Is.EqualTo($"{1000 + i}"));
                Assert.That(received[i].content, Is.EqualTo(Pattern(10 + i, i)));
            }
        }

        [Test]
        public void EncryptedLargeNode_RoundTripsThroughDecodeFrame()
        {
            // A 100 KB node: exercises the >= 64 KB length bytes on both the encode and the stream-decode side.
            var (a, b) = EncryptedPair();
            var queue = new ConcurrentQueue<BinaryNode>();
            var big = new BinaryNode("message") { attrs = { ["id"] = "ABCD" }, content = Pattern(100_000, 9) };
            var small = new BinaryNode("ack") { attrs = { ["id"] = "42" } };

            var wire = a.EncodeFrame(BufferWriter.EncodeBinaryNode(big).ToByteArray())
                .Concat(a.EncodeFrame(BufferWriter.EncodeBinaryNode(small).ToByteArray())).ToArray();

            for (var offset = 0; offset < wire.Length; offset += 30_000)
                b.DecodeFrame(wire[offset..Math.Min(wire.Length, offset + 30_000)], queue.Enqueue);

            var nodes = Collect(queue, 2);
            Assert.That(nodes.Select(n => n.tag), Is.EquivalentTo(new[] { "message", "ack" }));
            Assert.That(nodes.Single(n => n.tag == "message").content, Is.EqualTo(Pattern(100_000, 9)));
        }

        [Test]
        public void TamperedEncryptedFrame_IsDroppedWithoutCallback()
        {
            // Current behaviour of DecodeFrameNew: an authentication failure is swallowed and the frame ignored.
            var (a, b) = EncryptedPair();
            var node = new BinaryNode("message") { attrs = { ["id"] = "1" } };
            var frame = a.EncodeFrame(BufferWriter.EncodeBinaryNode(node).ToByteArray());
            frame[^1] ^= 0x01;

            var calls = 0;
            b.DecodeFrameNew(frame[3..], _ => calls++);
            Assert.That(calls, Is.EqualTo(0));
        }

        [Test]
        public void EncryptedFrames_MustBeDecodedInOrder()
        {
            var (a, b) = EncryptedPair();
            var f1 = a.EncodeFrame(BufferWriter.EncodeBinaryNode(new BinaryNode("one")).ToByteArray());
            var f2 = a.EncodeFrame(BufferWriter.EncodeBinaryNode(new BinaryNode("two")).ToByteArray());

            var calls = 0;
            b.DecodeFrameNew(f2[3..], _ => calls++); // counter 1 presented while the receiver expects 0
            Assert.That(calls, Is.EqualTo(0));
        }
    }
}
