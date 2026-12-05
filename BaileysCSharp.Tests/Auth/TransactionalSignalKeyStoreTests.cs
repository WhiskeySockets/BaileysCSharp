using BaileysCSharp.Core.Auth;
using Microsoft.Extensions.Time.Testing;

namespace BaileysCSharp.Tests.Auth
{
    public class TransactionalSignalKeyStoreTests
    {
        private static (TransactionalSignalKeyStore Tx, SpyStore Spy, RecordingLogger Log, FakeTimeProvider Time) Create(int retries = 10)
        {
            var spy = new SpyStore();
            var log = new RecordingLogger();
            var time = new FakeTimeProvider();
            var tx = new TransactionalSignalKeyStore(spy, log,
                new TransactionOptions { MaxCommitRetries = retries, DelayBetweenTries = TimeSpan.FromSeconds(1) }, time);
            return (tx, spy, log, time);
        }

        private static async Task PumpTime(Task task, FakeTimeProvider time)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!task.IsCompleted && DateTime.UtcNow < deadline)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(1);
            }
            Assert.That(task.IsCompleted, Is.True, "task did not complete");
        }

        [Test]
        public async Task Outside_Transaction_ReadsAndWritesGoStraightToInner()
        {
            var (tx, spy, _, _) = Create();
            Assert.That(tx.IsInTransaction, Is.False);
            await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            Assert.That(spy.SetCalls, Is.EqualTo(1));
            Assert.That(await tx.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("a"));
        }

        [Test]
        public async Task Writes_AreBufferedUntilCommit_AndVisibleInsideTransaction()
        {
            var (tx, spy, _, _) = Create();
            await tx.TransactionAsync(async () =>
            {
                Assert.That(tx.IsInTransaction, Is.True);
                await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
                Assert.That(spy.SetCalls, Is.EqualTo(0));
                Assert.That(await tx.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("a"));
                return 0;
            }, "k");
            Assert.That(tx.IsInTransaction, Is.False);
            Assert.That(spy.SetCalls, Is.EqualTo(1));
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("a"));
        }

        [Test]
        public async Task Transaction_ReturnsWorkResult_AndEmptyTransactionDoesNotWrite()
        {
            var (tx, spy, _, _) = Create();
            var result = await tx.TransactionAsync(() => Task.FromResult(42), "k");
            Assert.That(result, Is.EqualTo(42));
            Assert.That(spy.SetCalls, Is.EqualTo(0));
        }

        [Test]
        public async Task Reads_InsideTransaction_AreCached()
        {
            var (tx, spy, _, _) = Create();
            await spy.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            spy.GetCalls = 0;
            await tx.TransactionAsync(async () =>
            {
                await tx.GetOneAsync(SignalKeyTypes.LidMapping, "1");
                await tx.GetOneAsync(SignalKeyTypes.LidMapping, "1");
                await tx.GetOneAsync(SignalKeyTypes.LidMapping, "missing");
                await tx.GetOneAsync(SignalKeyTypes.LidMapping, "missing");
            }, "k");
            Assert.That(spy.GetCalls, Is.EqualTo(2)); // one per distinct fetch, misses cached for the tx
        }

        [Test]
        public async Task ExceptionInWork_DiscardsMutations_AndPropagates()
        {
            var (tx, spy, log, _) = Create();
            Assert.ThrowsAsync<InvalidOperationException>(() => tx.TransactionAsync<int>(async () =>
            {
                await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
                throw new InvalidOperationException("boom");
            }, "k"));
            Assert.That(spy.SetCalls, Is.EqualTo(0));
            Assert.That(await tx.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            Assert.That(tx.IsInTransaction, Is.False);
            Assert.That(log.Warnings, Has.Some.Contains("rolling back"));
            // the key gate was released: a new transaction on the same key runs
            Assert.That(await tx.TransactionAsync(() => Task.FromResult(1), "k"), Is.EqualTo(1));
        }

        [Test]
        public async Task DeleteThenGet_InsideTransaction_SeesDeletion_AndCommitDeletes()
        {
            var (tx, spy, _, _) = Create();
            await spy.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            await tx.TransactionAsync(async () =>
            {
                Assert.That(await tx.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("a"));
                await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", null);
                Assert.That(await tx.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            }, "k");
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
        }

        [Test]
        public async Task Nested_Transaction_JoinsOuter_EvenWithDifferentKey_SingleCommit()
        {
            var (tx, spy, _, _) = Create();
            await tx.TransactionAsync(async () =>
            {
                await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "outer");
                await tx.TransactionAsync(async () =>
                {
                    Assert.That(await tx.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("outer"));
                    await tx.SetOneAsync(SignalKeyTypes.LidMapping, "2", "inner");
                }, "other-key");
                Assert.That(spy.SetCalls, Is.EqualTo(0), "inner transaction must not commit on its own");
            }, "k");
            Assert.That(spy.SetCalls, Is.EqualTo(1));
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "2"), Is.EqualTo("inner"));
        }

        [Test]
        public async Task Nested_ExceptionInInner_RollsBackWholeTransaction()
        {
            var (tx, spy, _, _) = Create();
            Assert.ThrowsAsync<InvalidOperationException>(() => tx.TransactionAsync(async () =>
            {
                await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "outer");
                await tx.TransactionAsync<int>(() => throw new InvalidOperationException("inner"), "k");
                return 0;
            }, "k"));
            Assert.That(spy.SetCalls, Is.EqualTo(0));
        }

        [Test]
        public async Task Commit_RetriesAfterFailures_ThenSucceeds()
        {
            var (tx, spy, log, time) = Create();
            spy.FailNextSets = 2;
            var task = tx.TransactionAsync(async () => { await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a"); return 0; }, "k");
            await PumpTime(task, time);
            await task;
            Assert.That(spy.SetCalls, Is.EqualTo(3));
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("a"));
            Assert.That(log.Warnings.Count(w => w.Contains("failed to commit")), Is.EqualTo(2));
        }

        [Test]
        public async Task Commit_GivesUpAfterMaxRetries_AndThrowsLastError()
        {
            var (tx, spy, _, time) = Create(retries: 3);
            spy.FailNextSets = 100;
            var task = tx.TransactionAsync(async () => { await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a"); return 0; }, "k");
            await PumpTime(task, time);
            Assert.ThrowsAsync<IOException>(async () => await task);
            Assert.That(spy.SetCalls, Is.EqualTo(3));
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            Assert.That(tx.IsInTransaction, Is.False);
        }

        [Test]
        public async Task Commit_Cancelled_DuringRetryDelay_Throws()
        {
            var (tx, spy, _, _) = Create();
            spy.FailNextSets = 100;
            using var cts = new CancellationTokenSource();
            var task = tx.TransactionAsync(async () => { await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a"); return 0; }, "k", cts.Token);
            while (spy.SetCalls == 0) await Task.Delay(1);
            cts.Cancel();
            Assert.That(async () => await task, Throws.InstanceOf<OperationCanceledException>());
        }

        [Test]
        public async Task SameKey_Transactions_AreSerialised()
        {
            var (tx, _, _, _) = Create();
            var running = 0; var maxRunning = 0;
            await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => tx.TransactionAsync(async () =>
            {
                var now = Interlocked.Increment(ref running);
                lock (this) maxRunning = Math.Max(maxRunning, now);
                await Task.Delay(5);
                Interlocked.Decrement(ref running);
                return 0;
            }, "same")));
            Assert.That(maxRunning, Is.EqualTo(1));
        }

        [Test]
        public async Task DifferentKeys_Transactions_Overlap()
        {
            var (tx, _, _, _) = Create();
            var aIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var a = tx.TransactionAsync(async () => { aIn.SetResult(); await bIn.Task; return 0; }, "a");
            var b = tx.TransactionAsync(async () => { bIn.SetResult(); await aIn.Task; return 0; }, "b");
            // would deadlock (and time out) if the keys shared a gate
            var both = Task.WhenAll(a, b);
            Assert.That(await Task.WhenAny(both, Task.Delay(5000)), Is.SameAs(both));
        }

        [Test]
        public async Task SameKey_ConcurrentReadModifyWrite_HasNoLostUpdates()
        {
            var (tx, _, _, _) = Create();
            await tx.SetOneAsync(SignalKeyTypes.LidMapping, "counter", "0");
            await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => tx.TransactionAsync(async () =>
            {
                var current = int.Parse((await tx.GetOneAsync(SignalKeyTypes.LidMapping, "counter"))!);
                await Task.Yield();
                await tx.SetOneAsync(SignalKeyTypes.LidMapping, "counter", (current + 1).ToString());
                return 0;
            }, "acct")));
            Assert.That(await tx.GetOneAsync(SignalKeyTypes.LidMapping, "counter"), Is.EqualTo("50"));
        }

        [Test]
        public async Task Cancelled_Waiter_ReleasesItsGateReference()
        {
            var (tx, _, _, _) = Create();
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = tx.TransactionAsync(async () => { entered.SetResult(); await hold.Task; return 0; }, "k");
            await entered.Task;

            using var cts = new CancellationTokenSource(50);
            Assert.That(async () => await tx.TransactionAsync(() => Task.FromResult(0), "k", cts.Token), Throws.InstanceOf<OperationCanceledException>());

            hold.SetResult();
            await first;
            // the cancelled waiter did not leave the gate locked or leak
            Assert.That(await tx.TransactionAsync(() => Task.FromResult(7), "k"), Is.EqualTo(7));
        }

        [Test]
        public async Task ParallelChildren_InsideOneTransaction_ShareContext()
        {
            var (tx, spy, _, _) = Create();
            await tx.TransactionAsync(async () =>
            {
                await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
                {
                    Assert.That(tx.IsInTransaction, Is.True);
                    await tx.SetOneAsync(SignalKeyTypes.LidMapping, i.ToString(), $"v{i}");
                })));
                return 0;
            }, "k");
            Assert.That(spy.SetCalls, Is.EqualTo(1));
            Assert.That(await spy.GetAsync(SignalKeyTypes.LidMapping, Enumerable.Range(0, 20).Select(i => i.ToString()).ToArray()), Has.Count.EqualTo(20));
        }

        [Test]
        public async Task WriteAfterTransactionCompleted_FromDetachedTask_IsPersistedDirectly()
        {
            var (tx, spy, _, _) = Create();
            Task? late = null;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await tx.TransactionAsync(() =>
            {
                // fire-and-forget child inherits the (soon closed) context
                late = Task.Run(async () => { await release.Task; await tx.SetOneAsync(SignalKeyTypes.LidMapping, "late", "x"); });
                return Task.FromResult(0);
            }, "k");
            release.SetResult();
            await late!; // no longer throws
            Assert.That(await tx.GetOneAsync(SignalKeyTypes.LidMapping, "late"), Is.EqualTo("x"));
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "late"), Is.EqualTo("x"), "the write reached the store");
            Assert.That(tx.IsInTransaction, Is.False);
        }

        [Test]
        public async Task ReadAfterTransactionCompleted_FromDetachedTask_SeesTheStore()
        {
            var (tx, spy, _, _) = Create();
            await spy.SetOneAsync(SignalKeyTypes.LidMapping, "k1", "v1");
            Task<string?>? late = null;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await tx.TransactionAsync(() =>
            {
                late = Task.Run(async () => { await release.Task; return await tx.GetOneAsync(SignalKeyTypes.LidMapping, "k1"); });
                return Task.FromResult(0);
            }, "k");
            release.SetResult();
            Assert.That(await late!, Is.EqualTo("v1"));
        }

        [Test]
        public async Task DetachedTask_StartedInsideATransaction_DoesNotJoinIt()
        {
            var (tx, spy, _, _) = Create();
            await tx.TransactionAsync(async () =>
            {
                var detached = BaileysCSharp.Core.Utils.DetachedTask.Run(async () => { await tx.SetOneAsync(SignalKeyTypes.LidMapping, "d", "1"); });
                await detached; // would only be buffered in the transaction if the context flowed
                Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "d"), Is.EqualTo("1"));
            }, "k");
        }

        // ---------- pre-key handling ----------

        [Test]
        public async Task PreKeyDeletion_OfUnknownKey_InsideTransaction_IsSkipped()
        {
            var (tx, spy, log, _) = Create();
            await tx.TransactionAsync(async () => await tx.SetOneAsync(SignalKeyTypes.PreKey, "99", null), "k");
            Assert.That(spy.SetCalls, Is.EqualTo(0));
            Assert.That(log.Warnings, Has.Some.Contains("Skipping deletion of non-existent pre-key"));
        }

        [Test]
        public async Task PreKeyDeletion_OfLoadedKey_InsideTransaction_IsCommitted()
        {
            var (tx, spy, _, _) = Create();
            await spy.SetOneAsync(SignalKeyTypes.PreKey, "7", Keys.Pair(1));
            await tx.TransactionAsync(async () =>
            {
                Assert.That(await tx.GetOneAsync(SignalKeyTypes.PreKey, "7"), Is.Not.Null);
                await tx.SetOneAsync(SignalKeyTypes.PreKey, "7", null);
                Assert.That(await tx.GetOneAsync(SignalKeyTypes.PreKey, "7"), Is.Null);
            }, "k");
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.PreKey, "7"), Is.Null);
        }

        [Test]
        public async Task PreKeyDeletion_OfNotYetLoadedKey_InsideTransaction_IsSkippedLikeBaileys()
        {
            var (tx, spy, log, _) = Create();
            await spy.SetOneAsync(SignalKeyTypes.PreKey, "7", Keys.Pair(1));
            await tx.TransactionAsync(async () => await tx.SetOneAsync(SignalKeyTypes.PreKey, "7", null), "k");
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.PreKey, "7"), Is.Not.Null);
            Assert.That(log.Warnings, Has.Some.Contains("non-existent pre-key"));
        }

        [Test]
        public async Task PreKeyAddThenDelete_InsideTransaction_IsCommittedAsDelete()
        {
            var (tx, spy, _, _) = Create();
            await spy.SetOneAsync(SignalKeyTypes.PreKey, "8", Keys.Pair(1));
            await tx.TransactionAsync(async () =>
            {
                await tx.SetOneAsync(SignalKeyTypes.PreKey, "9", Keys.Pair(2));
                await tx.SetOneAsync(SignalKeyTypes.PreKey, "9", null);
            }, "k");
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.PreKey, "9"), Is.Null);
        }

        [Test]
        public async Task PreKeyDeletion_Outside_Transaction_ValidatedAgainstStore()
        {
            var (tx, spy, log, _) = Create();
            await spy.SetOneAsync(SignalKeyTypes.PreKey, "1", Keys.Pair(1));
            spy.SetCalls = 0;

            await tx.SetAsync(new SignalDataSet().Set(SignalKeyTypes.PreKey, "1", null).Set(SignalKeyTypes.PreKey, "2", null));
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.PreKey, "1"), Is.Null);
            Assert.That(log.Warnings, Has.Some.Contains("pre-key: 2"));
            // the unknown deletion was dropped from what reaches the store
            Assert.That(spy.Written.Last().Contains(SignalKeyTypes.PreKey, "2"), Is.False);
            Assert.That(spy.Written.Last().Contains(SignalKeyTypes.PreKey, "1"), Is.True);
        }

        [Test]
        public async Task NonTransactionalSet_WritesEachTypeSeparately()
        {
            var (tx, spy, _, _) = Create();
            await tx.SetAsync(new SignalDataSet().Set(SignalKeyTypes.LidMapping, "1", "a").Set(SignalKeyTypes.DeviceList, "1", new[] { "0" }));
            Assert.That(spy.SetCalls, Is.EqualTo(2));
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.DeviceList, "1"), Is.EqualTo(new[] { "0" }));
        }

        [Test]
        public async Task Session_ReadInTransaction_IsACopy()
        {
            var (tx, spy, _, _) = Create();
            await spy.SetOneAsync(SignalKeyTypes.Session, "1.0", Keys.Session("v1"));
            await tx.TransactionAsync(async () =>
            {
                var s = (await tx.GetOneAsync(SignalKeyTypes.Session, "1.0"))!;
                s.Version = "mutated-but-not-saved";
                Assert.That((await tx.GetOneAsync(SignalKeyTypes.Session, "1.0"))!.Version, Is.EqualTo("v1"));
            }, "k");
        }
    }
}
