using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Socket.Client;
using Microsoft.Extensions.Time.Testing;

namespace BaileysCSharp.Tests.Socket
{
    public class KeepAliveLoopTests
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

        private static async Task Until(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(1);
            Assert.That(condition(), Is.True, "condition not reached in time");
        }

        private static async Task Tick(FakeTimeProvider time)
        {
            time.Advance(Interval);
            await Task.Delay(20); // let the timer continuation run
        }

        [Test]
        public async Task SilentConnection_TriggersTimeout_AfterIntervalPlusFiveSeconds()
        {
            var time = new FakeTimeProvider();
            var pings = 0;
            Exception? timeout = null;
            var loop = new KeepAliveLoop(Interval, time, () => { Interlocked.Increment(ref pings); return Task.CompletedTask; }, ex => timeout = ex, () => true);
            using var cts = new CancellationTokenSource();
            var run = loop.Start(cts.Token);

            await Tick(time);                      // t=30s: baseline set, ping #1
            await Until(() => pings == 1);
            Assert.That(timeout, Is.Null);
            await Tick(time);                      // t=60s: 30s silence is within interval + 5s, ping #2
            await Until(() => pings == 2);
            Assert.That(timeout, Is.Null);
            await Tick(time);                      // t=90s: 60s silence > 35s
            await Until(() => timeout != null);

            Assert.That(timeout, Is.TypeOf<Boom>());
            Assert.That(((Boom)timeout!).Data.StatusCode, Is.EqualTo(408));
            await run.WaitAsync(TimeSpan.FromSeconds(10));   // the loop ended by itself
            Assert.That(pings, Is.EqualTo(2));
        }

        [Test]
        public async Task AnyInboundFrame_ResetsTheTimeout()
        {
            var time = new FakeTimeProvider();
            var pings = 0;
            Exception? timeout = null;
            var loop = new KeepAliveLoop(Interval, time, () => { Interlocked.Increment(ref pings); return Task.CompletedTask; }, ex => timeout = ex, () => true);
            using var cts = new CancellationTokenSource();
            var run = loop.Start(cts.Token);

            for (var i = 1; i <= 6; i++)
            {
                loop.NotifyReceived();             // traffic (not necessarily a ping response)
                await Tick(time);
                await Until(() => pings == i);
            }

            Assert.That(timeout, Is.Null);
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Test]
        public async Task FailingPing_IsNotFatal()
        {
            var time = new FakeTimeProvider();
            var pings = 0;
            Exception? timeout = null;
            var loop = new KeepAliveLoop(Interval, time, () => { Interlocked.Increment(ref pings); throw new IOException("ping failed"); }, ex => timeout = ex, () => true);
            using var cts = new CancellationTokenSource();
            var run = loop.Start(cts.Token);

            loop.NotifyReceived();
            await Tick(time);
            await Until(() => pings == 1);
            loop.NotifyReceived();
            await Tick(time);
            await Until(() => pings == 2);

            Assert.That(timeout, Is.Null);
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Test]
        public async Task ClosedConnection_SkipsPing()
        {
            var time = new FakeTimeProvider();
            var pings = 0;
            var loop = new KeepAliveLoop(Interval, time, () => { Interlocked.Increment(ref pings); return Task.CompletedTask; }, _ => { }, () => false);
            using var cts = new CancellationTokenSource();
            var run = loop.Start(cts.Token);

            loop.NotifyReceived();
            await Tick(time);
            Assert.That(pings, Is.Zero);
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Test]
        public async Task Cancel_StopsTheLoop()
        {
            var time = new FakeTimeProvider();
            var loop = new KeepAliveLoop(Interval, time, () => Task.CompletedTask, _ => Assert.Fail("must not time out"), () => true);
            using var cts = new CancellationTokenSource();
            var run = loop.Start(cts.Token);
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(run.IsCompletedSuccessfully, Is.True);
        }
    }
}
