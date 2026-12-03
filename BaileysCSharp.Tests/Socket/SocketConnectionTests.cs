using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket.Client;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using System.Collections.Concurrent;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>Reader loop, framing, ordered dispatch, single writer and close handling, all over a <see cref="FakeTransport"/>.</summary>
    public class SocketConnectionTests
    {
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private sealed class Harness : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public ConcurrentQueue<byte[]> Received { get; } = new();
            public ConcurrentQueue<Exception> Closed { get; } = new();
            public SocketConnection Connection { get; }

            public Harness(Func<BinaryNode, Task>? dispatch = null, Func<BinaryNode, bool>? onFrame = null, Func<byte[], BinaryNode>? decode = null, Func<byte[], byte[]>? encode = null)
            {
                Connection = new SocketConnection(
                    Transport,
                    decode ?? (frame => new BinaryNode("frame") { content = frame }),
                    encode ?? FakeTransport.Frame,
                    dispatch ?? (node => { Received.Enqueue((byte[])node.content!); return Task.CompletedTask; }),
                    onFrame,
                    Closed.Enqueue,
                    Quiet);
                Connection.Start();
            }

            public void Dispose() => Connection.Dispose();
        }

        private static void WaitFor(Func<bool> condition, string what)
            => Assert.That(SpinWait.SpinUntil(condition, Timeout), Is.True, $"timed out waiting for {what}");

        // ---------------------------------------------------------------- framing

        [Test]
        public void MultipleFramesInOneWsMessage_AreAllDispatchedInOrder()
        {
            using var h = new Harness();
            byte[] p1 = [1, 2, 3], p2 = [4], p3 = [5, 6];
            h.Transport.Push(FakeTransport.Frame(p1).Concat(FakeTransport.Frame(p2)).Concat(FakeTransport.Frame(p3)).ToArray());

            WaitFor(() => h.Received.Count == 3, "3 frames");
            Assert.That(h.Received.ToArray(), Is.EqualTo(new[] { p1, p2, p3 }).Using<byte[]>((a, b) => a.SequenceEqual(b)));
        }

        [Test]
        public void FrameSplitOverMessages_IsReassembled_EvenInsideTheHeader()
        {
            using var h = new Harness();
            var payload = Pattern(300, 7);
            var wire = FakeTransport.Frame(payload);

            h.Transport.Push(wire[..2]);   // half a length header
            h.Transport.Push(wire[2..10]);
            h.Transport.Push(wire[10..]);

            WaitFor(() => h.Received.Count == 1, "reassembled frame");
            Assert.That(h.Received.Single(), Is.EqualTo(payload));
        }

        [TestCase(0)]
        [TestCase(65_535)]
        [TestCase(65_536)]
        [TestCase(1 << 20)]
        public void LargeFrames_UseThe24BitLength(int length)
        {
            using var h = new Harness();
            var payload = Pattern(length, 3);
            var wire = FakeTransport.Frame(payload);
            // deliver in uneven WS messages (the receive buffer is smaller than the frame)
            for (var offset = 0; offset < wire.Length; offset += 40_000)
            {
                h.Transport.Push(wire[offset..Math.Min(wire.Length, offset + 40_000)]);
            }

            WaitFor(() => h.Received.Count == 1, "large frame");
            Assert.That(h.Received.Single(), Is.EqualTo(payload));
        }

        [Test]
        public void FrameDecoder_ByteByByte_AndBufferReuse()
        {
            var decoder = new FrameDecoder();
            var payloads = Enumerable.Range(1, 50).Select(i => Pattern(i * 37, i)).ToList();
            var wire = payloads.SelectMany(FakeTransport.Frame).ToArray();
            var frames = new List<byte[]>();

            foreach (var b in wire)
            {
                decoder.Append([b]);
                while (decoder.TryReadFrame(out var frame)) frames.Add(frame);
            }

            Assert.That(frames, Has.Count.EqualTo(payloads.Count));
            for (var i = 0; i < payloads.Count; i++) Assert.That(frames[i], Is.EqualTo(payloads[i]));
            Assert.That(decoder.Buffered, Is.Zero);
        }

        // ---------------------------------------------------------------- ordered dispatch

        [Test]
        public void Dispatch_IsStrictlyOrdered_EvenWhenHandlersAreAsyncAndSlowAtRandom()
        {
            var order = new List<int>();
            var orderCount = 0;
            var rnd = new Random(42);
            var delays = Enumerable.Range(0, 300).Select(_ => rnd.Next(0, 3)).ToArray();
            using var h = new Harness(async node =>
            {
                var i = BitConverter.ToInt32((byte[])node.content!);
                await Task.Delay(delays[i]);   // continuation resumes on another thread
                order.Add(i);                  // only ever touched by the single dispatcher, in sequence
                Volatile.Write(ref orderCount, order.Count);
            });

            for (var i = 0; i < 300; i++) h.Transport.Push(FakeTransport.Frame(BitConverter.GetBytes(i)));

            WaitFor(() => Volatile.Read(ref orderCount) == 300, "300 dispatches");
            Assert.That(order, Is.EqualTo(Enumerable.Range(0, 300)));
        }

        [Test]
        public void ThrowingHandler_DoesNotStopTheLoop()
        {
            var seen = new ConcurrentQueue<int>();
            using var h = new Harness(node =>
            {
                var i = BitConverter.ToInt32((byte[])node.content!);
                seen.Enqueue(i);
                if (i % 2 == 0) throw new InvalidOperationException("boom " + i);
                return Task.CompletedTask;
            });

            for (var i = 0; i < 10; i++) h.Transport.Push(FakeTransport.Frame(BitConverter.GetBytes(i)));

            WaitFor(() => seen.Count == 10, "all frames dispatched");
            Assert.That(seen.ToArray(), Is.EqualTo(Enumerable.Range(0, 10)));
            Assert.That(h.Closed, Is.Empty);
        }

        [Test]
        public void InlineHook_RunsOnTheReader_AndCanConsumeFrames()
        {
            var inline = new ConcurrentQueue<byte>();
            var gate = new TaskCompletionSource();
            using var h = new Harness(
                dispatch: async node => await gate.Task,   // a handler that is stuck must not starve the inline path
                onFrame: node =>
                {
                    var b = ((byte[])node.content!)[0];
                    inline.Enqueue(b);
                    return b == 9; // consume
                });

            h.Transport.Push(FakeTransport.Frame([1]));
            h.Transport.Push(FakeTransport.Frame([9]));
            h.Transport.Push(FakeTransport.Frame([2]));

            WaitFor(() => inline.Count == 3, "inline hook on all frames while the dispatcher is blocked");
            gate.SetResult();
        }

        // ---------------------------------------------------------------- close handling

        [Test]
        public void ServerCloseFrame_ReportsConnectionTerminated_Once()
        {
            using var h = new Harness();
            h.Transport.PushClose();

            WaitFor(() => h.Closed.Count == 1, "close notification");
            Assert.That(h.Closed.Single(), Is.TypeOf<Boom>());
            Assert.That(((Boom)h.Closed.Single()).Data.StatusCode, Is.EqualTo(428));
            Thread.Sleep(50);
            Assert.That(h.Closed, Has.Count.EqualTo(1));
        }

        [Test]
        public void TransportFailure_ReportsClose()
        {
            using var h = new Harness();
            h.Transport.FailReceive(new IOException("reset"));

            WaitFor(() => h.Closed.Count == 1, "close notification");
            Assert.That(h.Closed.Single(), Is.TypeOf<IOException>());
        }

        [Test]
        public void DecodeFailure_EndsTheConnection_InsteadOfDispatchingGarbage()
        {
            using var h = new Harness(decode: _ => throw new System.Security.Cryptography.CryptographicException("bad mac"));
            h.Transport.Push(FakeTransport.Frame([1, 2, 3]));

            WaitFor(() => h.Closed.Count == 1, "close notification");
            Assert.That(h.Received, Is.Empty);
        }

        [Test]
        public async Task StopAsync_IsGraceful_StopsAllLoops_AndRejectsFurtherSends()
        {
            using var h = new Harness();
            await h.Connection.StopAsync(TimeSpan.FromSeconds(2)).WaitAsync(Timeout);

            Assert.That(h.Connection.IsOpen, Is.False);
            var ex = Assert.ThrowsAsync<Boom>(async () => await h.Connection.SendAsync([1]));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(428));
            Assert.That(h.Closed, Is.Empty, "a deliberate stop is not a failure");
            await h.Connection.StopAsync(TimeSpan.FromSeconds(1)); // idempotent
        }

        // ---------------------------------------------------------------- single writer

        [Test]
        public async Task ConcurrentSends_AreSerialised_AndKeepEncodeOrderEqualToWireOrder()
        {
            var counter = 0; // deliberately not thread safe: the encoder must only ever run on the writer loop
            using var h = new Harness(encode: payload =>
            {
                var n = counter;
                counter = n + 1;
                return BitConverter.GetBytes(n).Concat(payload).ToArray();
            });

            const int tasks = 32, perTask = 100;
            await Task.WhenAll(Enumerable.Range(0, tasks).Select(t => Task.Run(async () =>
            {
                for (var i = 0; i < perTask; i++) await h.Connection.SendAsync([(byte)t]);
            }))).WaitAsync(Timeout);

            Assert.That(h.Transport.ConcurrentSendDetected, Is.False);
            var wire = h.Transport.Sent.ToArray();
            Assert.That(wire, Has.Length.EqualTo(tasks * perTask));
            Assert.That(wire.Select(w => BitConverter.ToInt32(w)), Is.EqualTo(Enumerable.Range(0, tasks * perTask)));
        }

        [Test]
        public async Task OrderOfSingleCaller_IsPreservedOnTheWire()
        {
            using var h = new Harness(encode: p => p);
            var sends = Enumerable.Range(0, 200).Select(i => h.Connection.SendAsync(BitConverter.GetBytes(i))).ToList();
            await Task.WhenAll(sends).WaitAsync(Timeout);
            Assert.That(h.Transport.Sent.Select(w => BitConverter.ToInt32(w)), Is.EqualTo(Enumerable.Range(0, 200)));
        }

        [Test]
        public async Task ConcurrentNoiseSends_AllDecryptWithTheMirrorNoise()
        {
            // real Noise write counter: if encryption order differed from wire order, the mirror would fail to decrypt
            var keyPair = CryptoUtils.GenerateKeyPair();
            var a = new NoiseHandler(keyPair, Quiet);
            var b = new NoiseHandler(keyPair, Quiet);
            a.FinishInit();
            b.FinishInit();
            b.DecKey = a.EncKey;
            b.EncKey = a.DecKey;
            a.SetIntro = true;

            using var h = new Harness(encode: a.EncodeFrame);
            const int tasks = 16, perTask = 60;
            await Task.WhenAll(Enumerable.Range(0, tasks).Select(t => Task.Run(async () =>
            {
                for (var i = 0; i < perTask; i++)
                {
                    var node = new BinaryNode("iq") { attrs = { ["id"] = $"{t}-{i}" } };
                    await h.Connection.SendAsync(BufferWriter.EncodeBinaryNode(node).ToByteArray());
                }
            }))).WaitAsync(Timeout);

            var decoder = new FrameDecoder();
            var ids = new List<string>();
            foreach (var wire in h.Transport.Sent)
            {
                decoder.Append(wire);
                while (decoder.TryReadFrame(out var frame)) ids.Add(b.DecodeFrameToNode(frame).attrs["id"]);
            }
            Assert.That(ids, Has.Count.EqualTo(tasks * perTask));
            // per caller the order is preserved
            for (var t = 0; t < tasks; t++)
            {
                Assert.That(ids.Where(x => x.StartsWith($"{t}-")).Select(x => int.Parse(x.Split('-')[1])), Is.EqualTo(Enumerable.Range(0, perTask)));
            }
        }

        [Test]
        public async Task WriterFailure_IsFatal_AndNotified()
        {
            using var h = new Harness(encode: _ => throw new InvalidOperationException("encode failed"));
            Assert.ThrowsAsync<InvalidOperationException>(async () => await h.Connection.SendAsync([1]));
            WaitFor(() => h.Closed.Count == 1, "fatal notification");
            await Task.Delay(10);
        }

        [Test]
        public async Task AfterEncodeHook_RunsBetweenEncodeAndSend()
        {
            var events = new ConcurrentQueue<string>();
            using var h = new Harness(encode: p => { events.Enqueue("encode"); return p; });
            await h.Connection.SendAsync([1], afterEncode: () => events.Enqueue("after")).WaitAsync(Timeout);
            Assert.That(events.ToArray(), Is.EqualTo(new[] { "encode", "after" }));
            Assert.That(h.Transport.Sent, Has.Count.EqualTo(1));
        }
    }
}
