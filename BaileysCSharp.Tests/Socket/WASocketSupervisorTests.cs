using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;

namespace BaileysCSharp.Tests.Socket
{
    public class WASocketSupervisorTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private sealed class Harness : IDisposable
        {
            public FakeTimeProvider Time { get; } = new();
            public ConcurrentQueue<WASocket> Sockets { get; } = new();
            public ConcurrentQueue<FakeTransport> Transports { get; } = new();
            public WASocketSupervisor Supervisor { get; }
            public CancellationTokenSource Cts { get; } = new();
            private readonly string _session = "sup-" + Guid.NewGuid().ToString("N");
            private SocketConfig? _config;

            public Harness(ReconnectPolicy? policy = null)
            {
                Supervisor = new WASocketSupervisor(Create, policy, Time);
                Supervisor.SocketCreated += socket => { Sockets.Enqueue(socket); return Task.CompletedTask; };
            }

            private WASocket Create()
            {
                var transport = new FakeTransport();
                Transports.Enqueue(transport);
                _config = new SocketConfig
                {
                    SessionName = _session,
                    Auth = new AuthenticationState { Creds = AuthenticationUtils.InitAuthCreds(), Keys = new InMemorySignalKeyStore() },
                    Logger = new DefaultLogger { Level = LogLevel.Fatal },
                    TransportFactory = () => transport,
                    TimeProvider = Time,
                };
                return new WASocket(_config);
            }

            public WASocket WaitForSocket(int count)
            {
                Assert.That(SpinWait.SpinUntil(() => Sockets.Count >= count, Timeout), Is.True, $"socket #{count} was not created");
                var socket = Sockets.ElementAt(count - 1);
                var transport = Transports.ElementAt(count - 1);
                Assert.That(SpinWait.SpinUntil(() => !transport.Sent.IsEmpty, Timeout), Is.True, "client hello not sent");
                return socket;
            }

            /// <summary>Closes the socket with a status code and waits until the supervisor reacted (i.e. disposed it).</summary>
            public async Task Close(WASocket socket, int code)
            {
                await socket.EndAsync(new Boom("test", new BoomData(code))).WaitAsync(Timeout);
            }

            public void Dispose()
            {
                Cts.Cancel();
                try { Directory.Delete(_config!.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        [Test]
        public async Task BackoffSchedule_IsExponential_From1sTo60s_AndStartsAgainAfterASuccessfulConnection()
        {
            using var h = new Harness();
            var run = h.Supervisor.RunAsync(h.Cts.Token);

            var expected = new[] { 1, 2, 4, 8, 16, 32, 60, 60 };
            for (var i = 0; i < expected.Length; i++)
            {
                var socket = h.WaitForSocket(i + 1);
                await h.Close(socket, 428);
                // not reconnected before the delay elapsed
                await Task.Delay(100);
                Assert.That(h.Sockets.Count, Is.EqualTo(i + 1), $"reconnected too early after close #{i + 1}");
                h.Time.Advance(TimeSpan.FromSeconds(expected[i]) - TimeSpan.FromMilliseconds(1));
                await Task.Delay(100);
                Assert.That(h.Sockets.Count, Is.EqualTo(i + 1), $"delay #{i + 1} should be {expected[i]} s");
                h.Time.Advance(TimeSpan.FromMilliseconds(1));
            }

            h.WaitForSocket(expected.Length + 1);
            h.Cts.Cancel();
            await run.WaitAsync(Timeout);
        }

        [Test]
        public async Task RestartRequired_ReconnectsImmediately_AndResetsTheBackoff()
        {
            using var h = new Harness();
            var run = h.Supervisor.RunAsync(h.Cts.Token);

            await h.Close(h.WaitForSocket(1), 428);
            await Task.Delay(100);
            h.Time.Advance(TimeSpan.FromSeconds(1)); // first backoff step
            await h.Close(h.WaitForSocket(2), 515);

            // no time advance needed
            var third = h.WaitForSocket(3);
            await h.Close(third, 428);
            await Task.Delay(100);
            h.Time.Advance(TimeSpan.FromSeconds(1)); // backoff restarted at 1 s
            h.WaitForSocket(4);

            h.Cts.Cancel();
            await run.WaitAsync(Timeout);
        }

        [TestCase(401)]
        [TestCase(440)]
        public async Task LoggedOut_AndConnectionReplaced_StopTheSupervisor(int code)
        {
            using var h = new Harness();
            var run = h.Supervisor.RunAsync(h.Cts.Token);

            await h.Close(h.WaitForSocket(1), code);

            await run.WaitAsync(Timeout);
            Assert.That(h.Sockets.Count, Is.EqualTo(1));
            Assert.That(h.Supervisor.LastStatusCode, Is.EqualTo(code));
            Assert.That(h.Supervisor.Current, Is.Null);
        }

        [Test]
        public async Task Cancellation_StopsTheSupervisor_AndClosesTheCurrentSocket()
        {
            using var h = new Harness();
            var run = h.Supervisor.RunAsync(h.Cts.Token);
            var socket = h.WaitForSocket(1);

            h.Cts.Cancel();
            await run.WaitAsync(Timeout);

            Assert.That(socket.IsClosed, Is.True);
            Assert.That(h.Transports.Single().IsOpen, Is.False);
            Assert.That(h.Sockets.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task Cancellation_DuringBackoff_StopsWithoutANewSocket()
        {
            using var h = new Harness();
            var run = h.Supervisor.RunAsync(h.Cts.Token);
            await h.Close(h.WaitForSocket(1), 428);
            await Task.Delay(100);

            h.Cts.Cancel();
            await run.WaitAsync(Timeout);
            Assert.That(h.Sockets.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task HandlersAttachedInSocketCreated_DoNotAccumulate()
        {
            using var h = new Harness();
            var received = new ConcurrentQueue<WASocket>();
            h.Supervisor.SocketCreated += socket =>
            {
                socket.Ev.On(BaileysEvents.ConnectionUpdate, s => { if (s.Connection == Core.Types.WAConnectionState.Close) received.Enqueue(socket); });
                return Task.CompletedTask;
            };
            var run = h.Supervisor.RunAsync(h.Cts.Token);

            await h.Close(h.WaitForSocket(1), 515);
            await h.Close(h.WaitForSocket(2), 401);
            await run.WaitAsync(Timeout);

            Assert.That(received, Has.Count.EqualTo(2));
            Assert.That(received.Distinct().Count(), Is.EqualTo(2));
        }

        [Test]
        public async Task FactoryFailure_IsRetriedWithBackoff()
        {
            var time = new FakeTimeProvider();
            var calls = 0;
            var supervisor = new WASocketSupervisor(() => { Interlocked.Increment(ref calls); throw new IOException("no config"); }, null, time);
            using var cts = new CancellationTokenSource();
            var run = supervisor.RunAsync(cts.Token);

            Assert.That(SpinWait.SpinUntil(() => calls == 1, Timeout), Is.True);
            await Task.Delay(100);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(SpinWait.SpinUntil(() => calls == 2, Timeout), Is.True);

            cts.Cancel();
            await run.WaitAsync(Timeout);
        }
    }
}
