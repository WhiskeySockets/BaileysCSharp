using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Tests.Auth;
using Microsoft.Extensions.Time.Testing;

namespace BaileysCSharp.Tests.Signal
{
    /// <summary>Baileys LIDMappingStore: storage layout, cache, both lookup directions and the USync fallback.</summary>
    public class LidMappingStoreTests
    {
        private sealed class Env
        {
            public InMemorySignalKeyStore Inner = new();
            public SpyStore Spy;
            public TransactionalSignalKeyStore Keys;
            public RecordingLogger Log = new();
            public FakeTimeProvider Time = new();
            public List<List<string>> UsyncCalls = new();
            public Dictionary<string, string> UsyncAnswers = new();
            public bool UsyncThrows;
            public LidMappingStore Store;

            public Env(bool withUsync = true)
            {
                Spy = new SpyStore(Inner);
                Keys = new TransactionalSignalKeyStore(Spy, Log, null, Time);
                Store = new LidMappingStore(Keys, Log, withUsync ? PnToLid : null, Time);
            }

            private Task<IReadOnlyList<LidMapping>?> PnToLid(IReadOnlyList<string> jids)
            {
                UsyncCalls.Add(jids.ToList());
                if (UsyncThrows) throw new InvalidOperationException("boom");
                IReadOnlyList<LidMapping> answers = jids.Where(UsyncAnswers.ContainsKey).Select(j => new LidMapping(j, UsyncAnswers[j])).ToList();
                return Task.FromResult<IReadOnlyList<LidMapping>?>(answers);
            }

            public async Task<string?> Raw(string id) => await Inner.GetOneAsync(SignalKeyTypes.LidMapping, id);
        }

        [Test]
        public async Task Store_WritesForwardAndReverseKeys()
        {
            var env = new Env();
            await env.Store.StoreLidPnMappingsAsync([new LidMapping("27123@s.whatsapp.net", "9001@lid")]);

            Assert.That(await env.Raw("27123"), Is.EqualTo("9001"));
            Assert.That(await env.Raw("9001_reverse"), Is.EqualTo("27123"));
        }

        [Test]
        public async Task Store_AcceptsSwappedPair()
        {
            var env = new Env();
            await env.Store.StoreLidPnMappingsAsync([new LidMapping("9001@lid", "27123@s.whatsapp.net")]);

            Assert.That(await env.Raw("27123"), Is.EqualTo("9001"));
            Assert.That(await env.Raw("9001_reverse"), Is.EqualTo("27123"));
        }

        [Test]
        public async Task Store_RejectsInvalidPairs_WithWarning()
        {
            var env = new Env();
            await env.Store.StoreLidPnMappingsAsync([
                new LidMapping("27123@s.whatsapp.net", "27124@s.whatsapp.net"),
                new LidMapping("1@lid", "2@lid"),
                new LidMapping("junk", "junk")]);

            Assert.That(env.Inner.Count, Is.EqualTo(0));
            Assert.That(env.Log.Warnings, Has.Count.EqualTo(3));
        }

        [Test]
        public async Task Store_SkipsMappingsThatAlreadyExist()
        {
            var env = new Env();
            await env.Store.StoreLidPnMappingsAsync([new LidMapping("27123@s.whatsapp.net", "9001@lid")]);
            var writes = env.Spy.SetCalls;

            await env.Store.StoreLidPnMappingsAsync([new LidMapping("27123@s.whatsapp.net", "9001@lid")]);

            Assert.That(env.Spy.SetCalls, Is.EqualTo(writes));
        }

        [Test]
        public async Task Store_ReplacesChangedLid()
        {
            var env = new Env();
            await env.Store.StoreLidPnMappingsAsync([new LidMapping("27123@s.whatsapp.net", "9001@lid")]);
            await env.Store.StoreLidPnMappingsAsync([new LidMapping("27123@s.whatsapp.net", "9002@lid")]);

            Assert.That(await env.Raw("27123"), Is.EqualTo("9002"));
            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.EqualTo("9002@lid"));
        }

        [Test]
        public async Task GetLidForPn_KeepsDevice_AndMapsHosted()
        {
            var env = new Env();
            await env.Store.StoreLidPnMappingsAsync([new LidMapping("27123@s.whatsapp.net", "9001@lid")]);

            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.EqualTo("9001@lid"));
            Assert.That(await env.Store.GetLidForPnAsync("27123:4@s.whatsapp.net"), Is.EqualTo("9001:4@lid"));
            Assert.That(await env.Store.GetLidForPnAsync("27123:99@hosted"), Is.EqualTo("9001:99@hosted.lid"));
        }

        [Test]
        public async Task GetLidForPn_ReadsPersistedStore_WhenCacheIsCold()
        {
            var env = new Env();
            await env.Inner.SetAsync(new SignalDataSet().Set(SignalKeyTypes.LidMapping, "27123", "9001"));

            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.EqualTo("9001@lid"));
            Assert.That(env.UsyncCalls, Is.Empty);
        }

        [Test]
        public async Task GetLidForPn_IsServedFromCache_AfterFirstRead()
        {
            var env = new Env();
            await env.Store.StoreLidPnMappingsAsync([new LidMapping("27123@s.whatsapp.net", "9001@lid")]);
            var reads = env.Spy.GetCalls;

            await env.Store.GetLidForPnAsync("27123@s.whatsapp.net");
            await env.Store.GetPnForLidAsync("9001@lid");

            Assert.That(env.Spy.GetCalls, Is.EqualTo(reads));
        }

        [Test]
        public async Task GetLidForPn_CacheExpiresAfterTtl()
        {
            var env = new Env();
            await env.Store.StoreLidPnMappingsAsync([new LidMapping("27123@s.whatsapp.net", "9001@lid")]);
            var reads = env.Spy.GetCalls;

            env.Time.Advance(TimeSpan.FromDays(4));
            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.EqualTo("9001@lid"), "still in the key store");
            Assert.That(env.Spy.GetCalls, Is.GreaterThan(reads));
        }

        [Test]
        public async Task GetLidForPn_NonPnJids_AreIgnored()
        {
            var env = new Env();
            Assert.That(await env.Store.GetLidForPnAsync("123@g.us"), Is.Null);
            Assert.That(await env.Store.GetLidForPnAsync("9001@lid"), Is.Null);
            Assert.That(env.UsyncCalls, Is.Empty);
        }

        [Test]
        public async Task GetPnForLid_ReturnsDeviceJid_FromReverseKey()
        {
            var env = new Env();
            await env.Inner.SetAsync(new SignalDataSet().Set(SignalKeyTypes.LidMapping, "9001_reverse", "27123"));

            Assert.That(await env.Store.GetPnForLidAsync("9001@lid"), Is.EqualTo("27123:0@s.whatsapp.net"));
            Assert.That(await env.Store.GetPnForLidAsync("9001:3@lid"), Is.EqualTo("27123:3@s.whatsapp.net"));
            Assert.That(await env.Store.GetPnForLidAsync("9001:99@hosted.lid"), Is.EqualTo("27123:99@hosted"));
            Assert.That(await env.Store.GetPnForLidAsync("7777@lid"), Is.Null);
        }

        [Test]
        public async Task GetPnForLid_NeverCallsUsync()
        {
            var env = new Env();
            Assert.That(await env.Store.GetPnForLidAsync("7777@lid"), Is.Null);
            Assert.That(env.UsyncCalls, Is.Empty);
        }

        [Test]
        public async Task UnknownPn_FallsBackToUsync_StoresAndReturnsDevices()
        {
            var env = new Env();
            env.UsyncAnswers["27123@s.whatsapp.net"] = "9001@lid";

            var result = await env.Store.GetLidsForPnsAsync(["27123@s.whatsapp.net", "27123:2@s.whatsapp.net"]);

            Assert.That(env.UsyncCalls, Has.Count.EqualTo(1));
            Assert.That(env.UsyncCalls[0], Is.EqualTo(new[] { "27123@s.whatsapp.net" }), "normalized, one entry per user");
            Assert.That(result!.Select(r => (r.Pn, r.Lid)), Is.EquivalentTo(new[]
            {
                ("27123@s.whatsapp.net", "9001@lid"), ("27123:2@s.whatsapp.net", "9001:2@lid")
            }));
            Assert.That(await env.Raw("27123"), Is.EqualTo("9001"), "learned mapping is persisted");

            await env.Store.GetLidForPnAsync("27123@s.whatsapp.net");
            Assert.That(env.UsyncCalls, Has.Count.EqualTo(1), "second lookup comes from the cache");
        }

        [Test]
        public async Task UnknownPn_WithoutAnswer_IsNotAskedAgainUntilNegativeTtlPasses()
        {
            var env = new Env();

            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.Null);
            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.Null);
            Assert.That(env.UsyncCalls, Has.Count.EqualTo(1));

            env.Time.Advance(TimeSpan.FromMinutes(11));
            env.UsyncAnswers["27123@s.whatsapp.net"] = "9001@lid";
            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.EqualTo("9001@lid"));
            Assert.That(env.UsyncCalls, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task UsyncFailure_ReturnsNull_AndIsRetriedNextTime()
        {
            var env = new Env { UsyncThrows = true };

            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.Null);
            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.Null);
            Assert.That(env.UsyncCalls, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task WithoutUsyncFunction_UnknownPn_IsNull()
        {
            var env = new Env(withUsync: false);
            Assert.That(await env.Store.GetLidForPnAsync("27123@s.whatsapp.net"), Is.Null);
        }

        [Test]
        public async Task ConcurrentIdenticalLookups_ShareOneUsyncCall()
        {
            var env = new Env();
            var gate = new TaskCompletionSource();
            var calls = 0;
            var store = new LidMappingStore(env.Keys, env.Log, async jids =>
            {
                Interlocked.Increment(ref calls);
                await gate.Task;
                return new[] { new LidMapping(jids[0], "9001@lid") };
            }, env.Time);

            var a = store.GetLidForPnAsync("27123@s.whatsapp.net");
            var b = store.GetLidForPnAsync("27123@s.whatsapp.net");
            gate.SetResult();

            Assert.That(await a, Is.EqualTo("9001@lid"));
            Assert.That(await b, Is.EqualTo("9001@lid"));
            Assert.That(calls, Is.EqualTo(1));
        }
    }
}
