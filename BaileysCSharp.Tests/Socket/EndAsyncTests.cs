using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.WABinary;
using System.Collections.Concurrent;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>Single-use socket lifecycle: exactly-once close, terminal state, Dispose ownership.</summary>
    public class EndAsyncTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private sealed class SpyKeyStore : ISignalKeyStore, IDisposable
        {
            private readonly InMemorySignalKeyStore _inner = new();
            public int DisposeCalls;
            public void Dispose() => Interlocked.Increment(ref DisposeCalls);
            public ValueTask<IReadOnlyDictionary<string, T>> GetAsync<T>(SignalKeyType<T> type, IReadOnlyCollection<string> ids, CancellationToken ct = default) where T : class => _inner.GetAsync(type, ids, ct);
            public ValueTask SetAsync(SignalDataSet data, CancellationToken ct = default) => _inner.SetAsync(data, ct);
            public ValueTask ClearAsync(CancellationToken ct = default) => _inner.ClearAsync(ct);
        }

        private sealed class Fixture : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public WASocket Socket { get; }
            public SpyKeyStore Keys { get; } = new();
            public ConcurrentQueue<ConnectionUpdate> Closes { get; } = new();
            private readonly SocketConfig _config;

            public Fixture()
            {
                _config = new SocketConfig
                {
                    SessionName = "end-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = AuthenticationUtils.InitAuthCreds(), Keys = Keys },
                    Logger = new DefaultLogger { Level = LogLevel.Fatal },
                    TransportFactory = () => Transport,
                };
                Socket = new WASocket(_config);
                Socket.Ev.On(BaileysEvents.ConnectionUpdate, s => { if (s.Connection == WAConnectionState.Close) Closes.Enqueue(s); });
            }

            public Task Connect()
            {
                var connect = Socket.ConnectAsync();
                Assert.That(SpinWait.SpinUntil(() => !Transport.Sent.IsEmpty, Timeout), Is.True, "client hello not sent");
                return connect;
            }

            public void Dispose()
            {
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(_config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static Exception[] Causes() => new Exception[]
        {
            new Boom("stream error", new BoomData(515)),
            new Boom("keep alive", new BoomData(408)),
            new Boom("transport", new BoomData(428)),
            new Boom("logout", new BoomData(401)),
            new Boom("replaced", new BoomData(440)),
            new Boom("qr exhausted", new BoomData(408)),
            new Boom("failure", new BoomData(500)),
            new InvalidOperationException("other"),
            new Boom("xmlstreamend", new BoomData(428)),
            null!, // user call
        };

        /// <summary>
        /// Pending work fails either with the cause of the close or, when it noticed the closed transport first (for example a query whose send
        /// failed), with Boom 428 "Connection Closed"; connect wraps a non-Boom cause in Boom 500. Which one is a race inside the connection; anything else is a bug.
        /// </summary>
        private static void AssertFailedWithCauseOrClosed(Exception thrown, Exception? cause)
        {
            if (cause != null && ReferenceEquals(thrown, cause))
                return;
            Assert.That(thrown, Is.TypeOf<Boom>(), $"failed with {thrown.GetType().Name}: {thrown.Message}");
            Assert.That(((Boom)thrown).Data.StatusCode, Is.AnyOf(428, 500), "428 closed, or 500 (bad session) when a connect wraps a non-Boom cause");
        }

        [Test]
        public async Task EndAsync_FailsPendingQueryAndConnect_WithTheCause_ForEveryKindOfCause()
        {
            // the deterministic version of the race in the concurrent test above: the winner may be any cause, including a non-Boom one
            foreach (var cause in Causes())
            {
                using var f = new Fixture();
                var connect = f.Connect();
                var query = f.Socket.Query(new BinaryNode("iq") { attrs = { ["type"] = "get" } });
                await f.Socket.EndAsync(cause).WaitAsync(Timeout);

                foreach (var pending in new[] { query, connect })
                {
                    var thrown = Assert.CatchAsync(async () => await pending.WaitAsync(Timeout))!;
                    AssertFailedWithCauseOrClosed(thrown, cause);
                }
            }
        }

        [Test]
        public async Task EndAsync_ConcurrentFromManyCauses_EmitsExactlyOneClose_AndJoinsTheLoops()
        {
            using var f = new Fixture();
            var connect = f.Connect();
            var query = f.Socket.Query(new BinaryNode("iq") { attrs = { ["type"] = "get" } });
            var causes = Causes();

            using var gate = new ManualResetEventSlim();
            var calls = Enumerable.Range(0, 100)
                .Select(i => Task.Run(async () => { gate.Wait(); await f.Socket.EndAsync(causes[i % causes.Length]); }))
                .ToArray();
            gate.Set();
            await Task.WhenAll(calls).WaitAsync(Timeout);

            Assert.That(f.Socket.IsClosed, Is.True);
            Assert.That(f.Closes, Has.Count.EqualTo(1));
            Assert.That(f.Transport.IsOpen, Is.False);

            // pending work fails with the cause that won the race (which of the 100 concurrent calls is first is not deterministic;
            // a non-Boom cause such as InvalidOperationException used to fail the old Boom-only assertion) or with Boom 428
            var cause = f.Closes.Single().LastDisconnect!.Error;
            foreach (var pending in new[] { query, connect })
            {
                var thrown = Assert.CatchAsync(async () => await pending.WaitAsync(Timeout))!;
                AssertFailedWithCauseOrClosed(thrown, cause);
            }

            // loops are joined: the reader no longer polls the transport
            var receives = f.Transport.ReceiveCalls;
            await Task.Delay(150);
            Assert.That(f.Transport.ReceiveCalls, Is.EqualTo(receives));

            // later calls neither emit again nor throw, and still return completed work
            await f.Socket.EndAsync(new Boom("again")).WaitAsync(Timeout);
            await Task.Delay(50);
            Assert.That(f.Closes, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task EndAsync_ReportsTheErrorOfTheFirstCause()
        {
            using var f = new Fixture();
            _ = f.Connect();
            var first = new Boom("first", new BoomData(440));
            await f.Socket.EndAsync(first).WaitAsync(Timeout);
            await f.Socket.EndAsync(new Boom("second", new BoomData(401))).WaitAsync(Timeout);
            Assert.That(f.Closes.Single().LastDisconnect!.Error, Is.SameAs(first));
        }

        [Test]
        public async Task EndAsync_OnASocketThatNeverConnected_EmitsOneClose()
        {
            using var f = new Fixture();
            await f.Socket.EndAsync();
            Assert.That(f.Closes, Has.Count.EqualTo(1));
            Assert.That(f.Socket.IsClosed, Is.True);
        }

        [Test]
        public async Task ClosedSocket_IsTerminal_CallsFailWith428_AndConnectThrows()
        {
            using var f = new Fixture();
            _ = f.Connect();
            await f.Socket.EndAsync().WaitAsync(Timeout);

            var query = Assert.ThrowsAsync<Boom>(async () => await f.Socket.Query(new BinaryNode("iq")).WaitAsync(Timeout));
            Assert.That(query!.Data.StatusCode, Is.EqualTo(428));
            var send = Assert.ThrowsAsync<Boom>(async () => await f.Socket.SendNodeAsync(new BinaryNode("presence")).WaitAsync(Timeout));
            Assert.That(send!.Data.StatusCode, Is.EqualTo(428));

            var ex = Assert.Throws<InvalidOperationException>(() => { _ = f.Socket.ConnectAsync(); });
            Assert.That(ex!.Message, Does.Contain("WASocketSupervisor"));
            Assert.That(f.Closes, Has.Count.EqualTo(1));
        }

        [Test]
        public void ConnectTwice_Throws()
        {
            using var f = new Fixture();
            _ = f.Connect();
            Assert.Throws<InvalidOperationException>(() => { _ = f.Socket.ConnectAsync(); });
        }

        [Test]
        public async Task SecondSocketInTheSameProcess_IsUnaffected()
        {
            using var a = new Fixture();
            using var b = new Fixture();
            _ = a.Connect();
            var bConnect = b.Connect();

            await a.Socket.EndAsync().WaitAsync(Timeout);

            Assert.That(a.Closes, Has.Count.EqualTo(1));
            Assert.That(b.Closes, Is.Empty);
            Assert.That(b.Socket.IsClosed, Is.False);
            Assert.That(b.Socket.IsConnected, Is.True);
            Assert.That(b.Transport.IsOpen, Is.True);
            Assert.That(b.Socket.GenerateMessageTag(), Is.Not.EqualTo(a.Socket.GenerateMessageTag()));

            // b still sends and fails its own handshake wait only when it is ended itself
            var sent = b.Transport.Sent.Count;
            var query = b.Socket.Query(new BinaryNode("iq") { attrs = { ["type"] = "get" } });
            Assert.That(SpinWait.SpinUntil(() => b.Transport.Sent.Count > sent, Timeout), Is.True);
            Assert.That(query.IsCompleted, Is.False);

            await b.Socket.EndAsync().WaitAsync(Timeout);
            Assert.ThrowsAsync<Boom>(async () => await query.WaitAsync(Timeout));
            Assert.ThrowsAsync<Boom>(async () => await bConnect.WaitAsync(Timeout));
        }

        [Test]
        public async Task Dispose_AfterClose_IsANoOp_ForTheCloseEvent()
        {
            var f = new Fixture();
            try
            {
                _ = f.Connect();
                await f.Socket.EndAsync(new Boom("bye", new BoomData(428))).WaitAsync(Timeout);
                Assert.That(f.Closes, Has.Count.EqualTo(1));

                Assert.DoesNotThrow(() => f.Socket.Dispose());
                Assert.DoesNotThrow(() => f.Socket.Dispose());
                await Task.Delay(50);
                Assert.That(f.Closes, Has.Count.EqualTo(1));
            }
            finally { f.Dispose(); }
        }

        [Test]
        public void Dispose_BeforeClose_EndsTheConnection_AndKeepsCallerOwnedObjects()
        {
            var f = new Fixture();
            try
            {
                _ = f.Connect();
                f.Socket.Dispose();

                Assert.That(f.Closes, Has.Count.EqualTo(1), "close is emitted before Dispose returns");
                Assert.That(f.Socket.IsClosed, Is.True);
                Assert.That(f.Transport.IsOpen, Is.False);
                Assert.That(f.Keys.DisposeCalls, Is.EqualTo(0), "keys belong to the caller");
            }
            finally { f.Dispose(); }
        }

        [Test]
        public async Task Dispose_OfAClosedSocket_DoesNotDisposeKeys()
        {
            var f = new Fixture();
            try
            {
                _ = f.Connect();
                await f.Socket.EndAsync().WaitAsync(Timeout);
                f.Socket.Dispose();
                Assert.That(f.Keys.DisposeCalls, Is.EqualTo(0));
            }
            finally { f.Dispose(); }
        }
    }
}
