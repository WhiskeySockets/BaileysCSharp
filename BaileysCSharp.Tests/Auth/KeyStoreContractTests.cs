using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.Group;
using Proto;

namespace BaileysCSharp.Tests.Auth
{
    /// <summary>Behaviour every <see cref="ISignalKeyStore"/> must have, run against the memory and file stores.</summary>
    public abstract class KeyStoreContractTests
    {
        // Tests run in parallel on one fixture instance, so every store gets its own temp dir.
        private readonly System.Collections.Concurrent.ConcurrentBag<TestFixtures> _dirs = new();
        protected abstract ISignalKeyStore CreateStore();
        protected string NewFolder() { var f = TestFixtures.Empty(); _dirs.Add(f); return f.Root; }

        [OneTimeTearDown] public void BaseTearDown() { foreach (var d in _dirs) d.Dispose(); }

        [Test]
        public async Task Get_Missing_ReturnsEmpty()
        {
            var store = CreateStore();
            var result = await store.GetAsync(SignalKeyTypes.PreKey, ["1", "2"]);
            Assert.That(result, Is.Empty);
            Assert.That(await store.GetOneAsync(SignalKeyTypes.PreKey, "1"), Is.Null);
        }

        [Test]
        public async Task SetThenGet_AllKeyTypes()
        {
            var store = CreateStore();
            var appKey = new Message.Types.AppStateSyncKeyData
            {
                KeyData = Google.Protobuf.ByteString.CopyFrom([1, 2, 3]),
                Timestamp = 99,
                Fingerprint = new Message.Types.AppStateSyncKeyFingerprint { RawId = 5, CurrentIndex = 6, DeviceIndexes = { 0, 1 } }
            };
            var hash = new LTHashState { Version = 4, IndexValueMap = { ["aWR4"] = new LTHashIndexValue { ValueMac = [7, 7] } } };
            hash.Hash[3] = 9;

            await store.SetAsync(new SignalDataSet()
                .Set(SignalKeyTypes.PreKey, "12", Keys.Pair(1))
                .Set(SignalKeyTypes.Session, "123.0", Keys.Session("vX"))
                .Set(SignalKeyTypes.SenderKey, "g@g.us::123.0::0", new byte[] { 1, 2 })
                .Set(SignalKeyTypes.SenderKeyMemory, "g@g.us", new SenderKeyMemory { ["123.0"] = true })
                .Set(SignalKeyTypes.AppStateSyncKey, "AAAA/b", appKey)
                .Set(SignalKeyTypes.AppStateSyncVersion, "regular_high", hash)
                .Set(SignalKeyTypes.LidMapping, "1234", "9999")
                .Set(SignalKeyTypes.DeviceList, "1234", new[] { "0", "3" })
                .Set(SignalKeyTypes.TcToken, "1234@lid", new TcTokenEntry { Token = [5], Timestamp = "10", SenderTimestamp = 11 })
                .Set(SignalKeyTypes.IdentityKey, "123.0", new byte[] { 5, 6 }));

            Assert.That((await store.GetOneAsync(SignalKeyTypes.PreKey, "12"))!.Private, Is.EqualTo(Keys.Pair(1).Private));
            Assert.That((await store.GetOneAsync(SignalKeyTypes.Session, "123.0"))!.Version, Is.EqualTo("vX"));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.SenderKey, "g@g.us::123.0::0"), Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That((await store.GetOneAsync(SignalKeyTypes.SenderKeyMemory, "g@g.us"))!["123.0"], Is.True);
            Assert.That(await store.GetOneAsync(SignalKeyTypes.AppStateSyncKey, "AAAA/b"), Is.EqualTo(appKey));
            var h = (await store.GetOneAsync(SignalKeyTypes.AppStateSyncVersion, "regular_high"))!;
            Assert.That(h.Version, Is.EqualTo(4));
            Assert.That(h.Hash[3], Is.EqualTo(9));
            Assert.That(h.IndexValueMap["aWR4"].ValueMac, Is.EqualTo(new byte[] { 7, 7 }));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.LidMapping, "1234"), Is.EqualTo("9999"));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.DeviceList, "1234"), Is.EqualTo(new[] { "0", "3" }));
            var tc = (await store.GetOneAsync(SignalKeyTypes.TcToken, "1234@lid"))!;
            Assert.That((tc.Token, tc.Timestamp, tc.SenderTimestamp), Is.EqualTo((new byte[] { 5 }, "10", (long?)11)));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.IdentityKey, "123.0"), Is.EqualTo(new byte[] { 5, 6 }));
        }

        [Test]
        public async Task SameId_InDifferentTypes_DoesNotCollide()
        {
            var store = CreateStore();
            await store.SetAsync(new SignalDataSet()
                .Set(SignalKeyTypes.LidMapping, "1", "lid")
                .Set(SignalKeyTypes.DeviceList, "1", new[] { "0" })
                .Set(SignalKeyTypes.IdentityKey, "1", new byte[] { 1 })
                .Set(SignalKeyTypes.SenderKey, "1", new byte[] { 2 }));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("lid"));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.DeviceList, "1"), Is.EqualTo(new[] { "0" }));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.IdentityKey, "1"), Is.EqualTo(new byte[] { 1 }));
            Assert.That(await store.GetOneAsync(SignalKeyTypes.SenderKey, "1"), Is.EqualTo(new byte[] { 2 }));
        }

        [Test]
        public async Task SetNull_Deletes_AndDeletingMissingIsHarmless()
        {
            var store = CreateStore();
            await store.SetOneAsync(SignalKeyTypes.PreKey, "1", Keys.Pair(1));
            await store.SetOneAsync(SignalKeyTypes.PreKey, "1", null);
            await store.SetOneAsync(SignalKeyTypes.PreKey, "never-existed", null);
            Assert.That(await store.GetOneAsync(SignalKeyTypes.PreKey, "1"), Is.Null);
        }

        [Test]
        public async Task Overwrite_ReplacesValue()
        {
            var store = CreateStore();
            await store.SetOneAsync(SignalKeyTypes.LidMapping, "1", "a");
            await store.SetOneAsync(SignalKeyTypes.LidMapping, "1", "b");
            Assert.That(await store.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.EqualTo("b"));
        }

        [Test]
        public async Task Get_MultipleIds_ReturnsOnlyExisting()
        {
            var store = CreateStore();
            await store.SetAsync(new SignalDataSet().Set(SignalKeyTypes.LidMapping, "1", "a").Set(SignalKeyTypes.LidMapping, "3", "c"));
            var result = await store.GetAsync(SignalKeyTypes.LidMapping, ["1", "2", "3"]);
            Assert.That(result.Keys, Is.EquivalentTo(new[] { "1", "3" }));
        }

        [Test]
        public async Task Clear_RemovesAllKeys()
        {
            var store = CreateStore();
            await store.SetAsync(new SignalDataSet().Set(SignalKeyTypes.LidMapping, "1", "a").Set(SignalKeyTypes.PreKey, "2", Keys.Pair(2)));
            await store.ClearAsync();
            Assert.That(await store.GetOneAsync(SignalKeyTypes.LidMapping, "1"), Is.Null);
            Assert.That(await store.GetOneAsync(SignalKeyTypes.PreKey, "2"), Is.Null);
        }

        [Test]
        public async Task Session_MutatingReturnedValue_DoesNotChangeStore()
        {
            var store = CreateStore();
            await store.SetOneAsync(SignalKeyTypes.Session, "1.0", Keys.Session("v1"));
            var a = (await store.GetOneAsync(SignalKeyTypes.Session, "1.0"))!;
            a.Version = "changed";
            Assert.That((await store.GetOneAsync(SignalKeyTypes.Session, "1.0"))!.Version, Is.EqualTo("v1"));
        }

        [Test]
        public async Task ConcurrentWritesAndReads_SameIds_NoLostUpdates()
        {
            var store = CreateStore();
            await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
            {
                await store.SetOneAsync(SignalKeyTypes.LidMapping, (i % 10).ToString(), $"v{i}");
                await store.GetOneAsync(SignalKeyTypes.LidMapping, (i % 10).ToString());
            })));
            var all = await store.GetAsync(SignalKeyTypes.LidMapping, Enumerable.Range(0, 10).Select(i => i.ToString()).ToArray());
            Assert.That(all, Has.Count.EqualTo(10));
        }
    }

    public class InMemorySignalKeyStoreTests : KeyStoreContractTests
    {
        protected override ISignalKeyStore CreateStore() => new InMemorySignalKeyStore();

        [Test]
        public async Task StoresClones_NotAliases()
        {
            var store = new InMemorySignalKeyStore();
            var original = Keys.Session("v1");
            await store.SetOneAsync(SignalKeyTypes.Session, "1.0", original);
            original.Version = "mutated";
            Assert.That((await store.GetOneAsync(SignalKeyTypes.Session, "1.0"))!.Version, Is.EqualTo("v1"));
        }
    }

    public class FileSignalKeyStoreContractTests : KeyStoreContractTests
    {
        protected override ISignalKeyStore CreateStore() => new FileSignalKeyStore(NewFolder());
    }
}
