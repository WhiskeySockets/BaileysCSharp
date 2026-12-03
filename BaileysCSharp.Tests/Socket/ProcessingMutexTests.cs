using BaileysCSharp.Core.Utils;
using System.Collections.Concurrent;

namespace BaileysCSharp.Tests.Socket
{
    public class ProcessingMutexTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        [Test]
        public async Task SameKey_RunsSequentially_InFifoOrder_AndIsHeldAcrossAwaits()
        {
            using var mutex = new ProcessingMutex();
            var inside = 0;
            var maxInside = 0;
            var order = new ConcurrentQueue<int>();

            var tasks = new List<Task>();
            for (var i = 0; i < 40; i++)
            {
                var n = i;
                tasks.Add(mutex.RunAsync("jid", async () =>
                {
                    var now = Interlocked.Increment(ref inside);
                    maxInside = Math.Max(maxInside, now);
                    order.Enqueue(n);
                    await Task.Delay(1);   // the lock must survive the await (and the thread hop)
                    await Task.Yield();
                    Interlocked.Decrement(ref inside);
                }));
                await Task.Yield();
            }
            await Task.WhenAll(tasks).WaitAsync(Timeout);

            Assert.That(maxInside, Is.EqualTo(1));
            Assert.That(order.ToArray(), Is.EqualTo(Enumerable.Range(0, 40)));
            Assert.That(mutex.ActiveKeyCount, Is.Zero, "idle keys must not leak");
        }

        [Test]
        public async Task DifferentKeys_RunConcurrently()
        {
            using var mutex = new ProcessingMutex();
            var bothInside = new TaskCompletionSource();
            var arrived = 0;

            Task Enter() => Task.Run(async () =>
            {
                if (Interlocked.Increment(ref arrived) == 2) bothInside.TrySetResult();
                await bothInside.Task; // would deadlock if the keys shared one lock
            });

            await Task.WhenAll(mutex.RunAsync("a", Enter), mutex.RunAsync("b", Enter)).WaitAsync(Timeout);
        }

        [Test]
        public async Task ExceptionPropagates_AndTheLockIsReleased()
        {
            using var mutex = new ProcessingMutex();

            var ex = Assert.ThrowsAsync<InvalidOperationException>(async () => await mutex.RunAsync("k", () => throw new InvalidOperationException("keyed")));
            Assert.That(ex!.Message, Is.EqualTo("keyed"));
            Assert.ThrowsAsync<InvalidOperationException>(async () => await mutex.RunAsync(async () => { await Task.Yield(); throw new InvalidOperationException("global"); }));

            // both must be usable again
            var ran = 0;
            await mutex.RunAsync("k", () => { ran++; return Task.CompletedTask; }).WaitAsync(Timeout);
            await mutex.RunAsync(() => { ran++; return Task.CompletedTask; }).WaitAsync(Timeout);
            Assert.That(ran, Is.EqualTo(2));
            Assert.That(mutex.ActiveKeyCount, Is.Zero);
        }

        [Test]
        public async Task QueuedWork_StillRuns_AfterAnEarlierItemFailed()
        {
            using var mutex = new ProcessingMutex();
            var gate = new TaskCompletionSource();
            var failing = mutex.RunAsync("k", async () => { await gate.Task; throw new InvalidOperationException(); });
            var ran = false;
            var queued = mutex.RunAsync("k", () => { ran = true; return Task.CompletedTask; });

            gate.SetResult();
            Assert.ThrowsAsync<InvalidOperationException>(async () => await failing);
            await queued.WaitAsync(Timeout);
            Assert.That(ran, Is.True);
        }

        [Test]
        public async Task GlobalLock_ReturnsValues_AndSerialises()
        {
            using var mutex = new ProcessingMutex();
            var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => mutex.RunAsync(async () => { await Task.Yield(); return i * 2; }))).WaitAsync(Timeout);
            Assert.That(results, Is.EqualTo(Enumerable.Range(0, 20).Select(i => i * 2)));
        }
    }
}
