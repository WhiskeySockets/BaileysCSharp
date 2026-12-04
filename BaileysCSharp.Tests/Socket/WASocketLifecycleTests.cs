using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.WABinary;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// The real socket object graph over a <see cref="FakeTransport"/> (no network): close handling, pending query
    /// failure, connect/handshake timeout. The Noise handshake itself is never answered, so the connection stays in the handshake phase.
    /// </summary>
    public class WASocketLifecycleTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private sealed class Fixture : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public FakeTimeProvider Time { get; } = new();
            public WASocket Socket { get; }
            public ConcurrentQueue<ConnectionUpdate> Closes { get; } = new();
            private readonly string _session = "lifecycle-" + Guid.NewGuid().ToString("N");
            private readonly SocketConfig _config;

            public Fixture(bool fakeTime = false)
            {
                _config = new SocketConfig
                {
                    SessionName = _session,
                    Auth = new AuthenticationState { Creds = AuthenticationUtils.InitAuthCreds(), Keys = new InMemorySignalKeyStore() },
                    Logger = new DefaultLogger { Level = LogLevel.Fatal },
                    TransportFactory = () => Transport,
                };
                if (fakeTime) _config.TimeProvider = Time;
                Socket = new WASocket(_config);
                Socket.Ev.On(BaileysEvents.ConnectionUpdate, s => { if (s.Connection == WAConnectionState.Close) Closes.Enqueue(s); });
            }

            public void WaitForClientHello()
                => Assert.That(SpinWait.SpinUntil(() => !Transport.Sent.IsEmpty, Timeout), Is.True, "client hello not sent");

            public void Dispose()
            {
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(_config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        [Test]
        public async Task ServerClose_FailsPendingQueriesAndTheHandshake_AndEmitsCloseOnce()
        {
            using var f = new Fixture();
            var connect = f.Socket.ConnectAsync();
            f.WaitForClientHello();

            var q1 = f.Socket.Query(new BinaryNode("iq") { attrs = { ["type"] = "get", ["xmlns"] = "w:p" } });
            var q2 = f.Socket.Query(new BinaryNode("iq") { attrs = { ["type"] = "get", ["xmlns"] = "w:p" } });
            Assert.That(SpinWait.SpinUntil(() => f.Transport.Sent.Count >= 3, Timeout), Is.True);
            Assert.That(q1.IsCompleted || q2.IsCompleted, Is.False);

            f.Transport.PushClose();

            foreach (var query in new[] { q1, q2 })
            {
                var ex = Assert.ThrowsAsync<Boom>(async () => await query.WaitAsync(Timeout));
                Assert.That(ex!.Data.StatusCode, Is.EqualTo(428));
            }
            Assert.ThrowsAsync<Boom>(async () => await connect.WaitAsync(Timeout));

            Assert.That(SpinWait.SpinUntil(() => f.Closes.Count >= 1, Timeout), Is.True);
            await Task.Delay(100);
            Assert.That(f.Closes, Has.Count.EqualTo(1));
            Assert.That(f.Closes.Single().LastDisconnect!.Error, Is.TypeOf<Boom>());

            // new queries on the closed connection fail immediately
            Assert.ThrowsAsync<Boom>(async () => await f.Socket.Query(new BinaryNode("iq")).WaitAsync(Timeout));
            Assert.That(f.Socket.IsConnected, Is.False);
        }

        [Test]
        public async Task HandshakeTimeout_EndsTheConnection_With408()
        {
            using var f = new Fixture(fakeTime: true);
            var connect = f.Socket.ConnectAsync();
            f.WaitForClientHello();

            f.Time.Advance(TimeSpan.FromMilliseconds(f.Socket.SocketConfig.ConnectTimeoutMs + 1000));

            var ex = Assert.ThrowsAsync<Boom>(async () => await connect.WaitAsync(Timeout));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(408));
            Assert.That(SpinWait.SpinUntil(() => f.Closes.Count == 1, Timeout), Is.True);
            await Task.Delay(50);
            Assert.That(f.Closes, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task QueryTimeout_UsesDefaultQueryTimeoutMs()
        {
            using var f = new Fixture(fakeTime: true);
            var connect = f.Socket.ConnectAsync();
            f.WaitForClientHello();

            var query = f.Socket.Query(new BinaryNode("iq") { attrs = { ["type"] = "get" } });
            await Task.Delay(50);
            f.Time.Advance(TimeSpan.FromMilliseconds(f.Socket.SocketConfig.DefaultQueryTimeoutMs - 1000));
            Assert.That(query.IsCompleted, Is.False);
            f.Time.Advance(TimeSpan.FromSeconds(2));

            var ex = Assert.ThrowsAsync<Boom>(async () => await query.WaitAsync(Timeout));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(408));
            _ = connect; // the handshake wait (20 s) elapsed on the same fake clock and ended the connection; irrelevant here
        }

        [Test]
        public void WsDisconnect_EmitsClose_AndStopsTheTransport()
        {
            using var f = new Fixture();
            _ = f.Socket.ConnectAsync();
            f.WaitForClientHello();

            f.Socket.WSDisconnect();

            Assert.That(SpinWait.SpinUntil(() => f.Closes.Count == 1, Timeout), Is.True);
            Assert.That(SpinWait.SpinUntil(() => !f.Transport.IsOpen, Timeout), Is.True);
        }
    }
}
