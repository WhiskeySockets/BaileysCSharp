using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Socket.Client;
using BaileysCSharp.Core.WABinary;
using Microsoft.Extensions.Time.Testing;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>Query/response correlation: timeout, cleanup, fail-all on close, duplicate ids.</summary>
    public class PendingQueriesTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        private static BinaryNode Response(string id) => new("iq") { attrs = { ["id"] = id, ["type"] = "result" } };

        private static async Task WaitForCount(PendingQueries q, int count)
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (q.Count != count && DateTime.UtcNow < deadline) await Task.Delay(1);
            Assert.That(q.Count, Is.EqualTo(count));
        }

        [Test]
        public async Task Response_CompletesTheMatchingQuery_AndRemovesIt()
        {
            var q = new PendingQueries();
            var query = q.QueryAsync("a", () => Task.CompletedTask, Timeout, TimeProvider.System);
            await WaitForCount(q, 1);

            Assert.That(q.TryComplete(Response("other")), Is.False);
            Assert.That(q.TryComplete(Response("a")), Is.True);

            Assert.That((await query).attrs["id"], Is.EqualTo("a"));
            Assert.That(q.Count, Is.Zero);
        }

        [Test]
        public async Task QueryIsRegisteredBeforeSend_SoAnImmediateResponseIsNotLost()
        {
            var q = new PendingQueries();
            var query = q.QueryAsync("fast", () =>
            {
                Assert.That(q.TryComplete(Response("fast")), Is.True); // response arrives "during" the send
                return Task.CompletedTask;
            }, Timeout, TimeProvider.System);

            Assert.That((await query.WaitAsync(Timeout)).attrs["id"], Is.EqualTo("fast"));
        }

        [Test]
        public async Task Timeout_FailsWith408_RemovesTheEntry_AndLateResponseIsIgnored()
        {
            var q = new PendingQueries();
            var time = new FakeTimeProvider();
            var query = q.QueryAsync("slow", () => Task.CompletedTask, TimeSpan.FromSeconds(60), time);
            await WaitForCount(q, 1);

            time.Advance(TimeSpan.FromSeconds(59));
            Assert.That(query.IsCompleted, Is.False);
            time.Advance(TimeSpan.FromSeconds(2));

            var ex = Assert.ThrowsAsync<Boom>(async () => await query);
            Assert.That(ex!.Message, Is.EqualTo("Timed out waiting for response to query slow"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(408));
            Assert.That(ex.Data.Data, Is.EquivalentTo(new Dictionary<string, string> { ["msgId"] = "slow", ["timeoutMs"] = "60000" }));
            Assert.That(q.Count, Is.Zero);
            Assert.That(q.TryComplete(Response("slow")), Is.False);
        }

        [Test]
        public async Task FailAll_FailsEveryPendingQuery_With428()
        {
            var q = new PendingQueries();
            var queries = Enumerable.Range(0, 20).Select(i => q.QueryAsync($"q{i}", () => Task.CompletedTask, Timeout, TimeProvider.System)).ToList();
            await WaitForCount(q, 20);

            q.FailAll();

            foreach (var query in queries)
            {
                var ex = Assert.ThrowsAsync<Boom>(async () => await query);
                Assert.That(ex!.Data.StatusCode, Is.EqualTo(428));
            }
            Assert.That(q.Count, Is.Zero);
        }

        [Test]
        public async Task FailAll_PropagatesTheCloseReason()
        {
            var q = new PendingQueries();
            var query = q.QueryAsync("x", () => Task.CompletedTask, Timeout, TimeProvider.System);
            await WaitForCount(q, 1);
            var reason = new Boom("Stream Errored (conflict)", new BoomData(440));

            q.FailAll(reason);

            Assert.That(Assert.ThrowsAsync<Boom>(async () => await query), Is.SameAs(reason));
        }

        [Test]
        public void AfterClose_NewQueriesFailImmediately_UntilReopened()
        {
            var q = new PendingQueries();
            q.FailAll();

            var sent = false;
            Assert.ThrowsAsync<Boom>(async () => await q.QueryAsync("late", () => { sent = true; return Task.CompletedTask; }, Timeout, TimeProvider.System));
            Assert.That(sent, Is.False);

            q.Open();
            var ok = q.QueryAsync("again", () => { q.TryComplete(Response("again")); return Task.CompletedTask; }, Timeout, TimeProvider.System);
            Assert.That(ok.Wait(Timeout), Is.True);
        }

        [Test]
        public async Task DuplicateId_IsRejected_WithoutDisturbingTheFirstQuery()
        {
            var q = new PendingQueries();
            var first = q.QueryAsync("dup", () => Task.CompletedTask, Timeout, TimeProvider.System);
            await WaitForCount(q, 1);

            var ex = Assert.ThrowsAsync<Boom>(async () => await q.QueryAsync("dup", () => Task.CompletedTask, Timeout, TimeProvider.System));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(409));
            Assert.That(ex.Data.Data["msgId"], Is.EqualTo("dup"));
            Assert.That(q.Count, Is.EqualTo(1));
            Assert.That(q.TryComplete(Response("dup")), Is.True);
            await first;
        }

        [Test]
        public async Task LateDuplicateResponse_IsReportedAndDropped_WithoutChangingTheResult()
        {
            var duplicates = new List<string>();
            var q = new PendingQueries(duplicates.Add);
            var first = Response("d");
            first.attrs["n"] = "1";
            var second = Response("d");
            second.attrs["n"] = "2";
            // both arrive while the query is still registered (here: during the send), before it could unregister itself
            var query = q.QueryAsync("d", () =>
            {
                Assert.That(q.TryComplete(first), Is.True);
                Assert.That(q.TryComplete(second), Is.False);
                return Task.CompletedTask;
            }, Timeout, TimeProvider.System);

            Assert.That((await query.WaitAsync(Timeout)).attrs["n"], Is.EqualTo("1"));
            Assert.That(duplicates, Is.EqualTo(new[] { "d" }));

            // once the query finished, a later response with that id is just an unknown id
            Assert.That(q.TryComplete(Response("d")), Is.False);
            Assert.That(duplicates, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task SendFailure_PropagatesAndRemovesTheEntry()
        {
            var q = new PendingQueries();
            Assert.ThrowsAsync<IOException>(async () => await q.QueryAsync("s", () => Task.FromException(new IOException("x")), Timeout, TimeProvider.System));
            Assert.That(q.Count, Is.Zero);
            await Task.CompletedTask;
        }

        [Test]
        public async Task Cancellation_RemovesTheEntry()
        {
            var q = new PendingQueries();
            using var cts = new CancellationTokenSource();
            var query = q.QueryAsync("c", () => Task.CompletedTask, Timeout, TimeProvider.System, cts.Token);
            await WaitForCount(q, 1);
            cts.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await query);
            Assert.That(q.Count, Is.Zero);
        }

        [Test]
        public async Task ResponseContinuations_DoNotRunInlineOnTheCompletingThread()
        {
            var q = new PendingQueries();
            var completingThread = -1;
            var continuationThread = -2;
            var query = q.QueryAsync("t", () => Task.CompletedTask, Timeout, TimeProvider.System);
            await WaitForCount(q, 1);
            var continued = query.ContinueWith(_ => continuationThread = Environment.CurrentManagedThreadId, TaskContinuationOptions.ExecuteSynchronously);

            completingThread = Environment.CurrentManagedThreadId;
            q.TryComplete(Response("t"));
            await continued.WaitAsync(Timeout);
            // QueryAsync awaits the TCS, whose continuations are asynchronous (RunContinuationsAsynchronously)
            Assert.That(continuationThread, Is.Not.EqualTo(completingThread));
        }
    }
}
