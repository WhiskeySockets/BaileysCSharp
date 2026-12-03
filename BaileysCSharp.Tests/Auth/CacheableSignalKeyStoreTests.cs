using BaileysCSharp.Core.Auth;
using Microsoft.Extensions.Time.Testing;

namespace BaileysCSharp.Tests.Auth
{
    public class CacheableSignalKeyStoreTests
    {
        private static (CacheableSignalKeyStore Cache, SpyStore Spy, FakeTimeProvider Time) Create(int? sizeLimit = null)
        {
            var spy = new SpyStore();
            var time = new FakeTimeProvider();
            var cache = new CacheableSignalKeyStore(spy, null, new TtlSignalCache(sizeLimit: sizeLimit, timeProvider: time));
            return (cache, spy, time);
        }

        [Test]
        public async Task Get_HitsInnerOnce_ThenServesFromCache()
        {
            var (cache, spy, _) = Create();
            await spy.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            spy.GetCalls = 0;
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("a"));
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("a"));
            Assert.That(spy.GetCalls, Is.EqualTo(1));
        }

        [Test]
        public async Task Entries_ExpireAfterFiveMinutes_AbsoluteFromSet()
        {
            var (cache, spy, time) = Create();
            await spy.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1");
            spy.GetCalls = 0;

            time.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
            await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"); // read does not extend TTL
            Assert.That(spy.GetCalls, Is.EqualTo(0));

            time.Advance(TimeSpan.FromSeconds(2));
            await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1");
            Assert.That(spy.GetCalls, Is.EqualTo(1));
        }

        [Test]
        public async Task Misses_AreNotCached()
        {
            var (cache, spy, _) = Create();
            await cache.GetOneAsync(SignalKeyTypes.LidMapping, "nope");
            await cache.GetOneAsync(SignalKeyTypes.LidMapping, "nope");
            Assert.That(spy.GetCalls, Is.EqualTo(2));
            // a value that appears later in the store is found
            await spy.SetOneAsync(SignalKeyTypes.LidMapping, "nope", "now");
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "nope"), Is.EqualTo("now"));
        }

        [Test]
        public async Task Set_WritesThroughAndPopulatesCache()
        {
            var (cache, spy, _) = Create();
            await cache.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            spy.GetCalls = 0;
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("a"));
            Assert.That(spy.GetCalls, Is.EqualTo(0));
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("a"));
        }

        [Test]
        public async Task Delete_IsCachedAsTombstone_AndDoesNotResurrect()
        {
            var (cache, spy, _) = Create();
            await cache.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            await cache.SetOneAsync(SignalKeyTypes.LidMapping, "1", null);
            spy.GetCalls = 0;
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            Assert.That(spy.GetCalls, Is.EqualTo(0));
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
        }

        [Test]
        public async Task Tombstone_ExpiresToo()
        {
            var (cache, spy, time) = Create();
            await spy.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            await cache.SetOneAsync(SignalKeyTypes.LidMapping, "1", null);
            await spy.SetOneAsync(SignalKeyTypes.LidMapping, "1", "written-behind-our-back");
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            time.Advance(TimeSpan.FromMinutes(6));
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("written-behind-our-back"));
        }

        [Test]
        public async Task FailedInnerWrite_DoesNotLeaveUnpersistedValuesInCache()
        {
            var (cache, spy, _) = Create();
            spy.FailNextSets = 1;
            Assert.ThrowsAsync<IOException>(async () => await cache.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a"));
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
        }

        [Test]
        public async Task Session_IsClonedOnReadAndWrite()
        {
            var (cache, _, _) = Create();
            var original = Keys.Session("v1");
            await cache.SetOneAsync(SignalKeyTypes.Session, "1.0", original);
            original.Version = "mutated";
            var read = (await cache.GetOneAsync(SignalKeyTypes.Session, "1.0"))!;
            Assert.That(read.Version, Is.EqualTo("v1"));
            read.Version = "mutated2";
            Assert.That((await cache.GetOneAsync(SignalKeyTypes.Session, "1.0"))!.Version, Is.EqualTo("v1"));
        }

        [Test]
        public async Task SizeLimit_EvictsOldestEntries()
        {
            var (cache, spy, time) = Create(sizeLimit: 10);
            for (var i = 0; i < 10; i++)
            {
                await cache.SetOneAsync(SignalKeyTypes.LidMapping, i.ToString(), "v");
                time.Advance(TimeSpan.FromSeconds(1));
            }
            await cache.SetOneAsync(SignalKeyTypes.LidMapping, "10", "v"); // over the limit
            spy.GetCalls = 0;
            await cache.GetOneAsync(SignalKeyTypes.LidMapping, "10"); // newest stays cached
            Assert.That(spy.GetCalls, Is.EqualTo(0));
            await cache.GetOneAsync(SignalKeyTypes.LidMapping, "0");  // oldest was evicted
            Assert.That(spy.GetCalls, Is.EqualTo(1));
        }

        [Test]
        public async Task Clear_EmptiesCacheAndInner()
        {
            var (cache, spy, _) = Create();
            await cache.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            await cache.ClearAsync();
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            Assert.That(await spy.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
        }

        [Test]
        public async Task TransactionalOverCacheable_UncommittedWritesNeverReachCache()
        {
            var (cache, spy, _) = Create();
            var tx = new TransactionalSignalKeyStore(cache, new RecordingLogger());
            Assert.ThrowsAsync<InvalidOperationException>(() => tx.TransactionAsync<int>(async () =>
            {
                await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "uncommitted");
                throw new InvalidOperationException();
            }, "k"));
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            await tx.TransactionAsync(async () => await tx.SetOneAsync(SignalKeyTypes.LidMapping, "1", "committed"), "k");
            Assert.That(await cache.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("committed"));
        }
    }
}
