using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Auth
{
    /// <summary>
    /// FileKeyStore persists each key as &lt;root&gt;/&lt;folder prefix&gt;/&lt;id&gt;.json. Every test works in its own temp
    /// directory (see TestFixtures), so the fixture is parallel-safe and nothing is written under bin/.
    /// FileKeyStore hard-codes '\' as path separator, hence the Windows platform filter.
    /// </summary>
    [Platform("Win")]
    public class FileKeyStoreTests
    {
        private static PreKeyPair Key(uint id) => new(id, Curve.GenerateKeyPair());

        [Test]
        public void Constructor_CreatesTheDirectory()
        {
            using var fx = TestFixtures.Empty();
            var root = fx.PathTo("nested", "store");
            using var store = new FileKeyStore(root);
            Assert.That(Directory.Exists(root), Is.True);
        }

        [Test]
        public void SetThenGet_RoundTripsThroughAFreshStore()
        {
            using var fx = TestFixtures.Empty();
            var key = Key(7);
            using (var writer = new FileKeyStore(fx.Root))
                writer.Set("7", key);

            Assert.That(File.Exists(fx.PathTo("pre-key", "7.json")), Is.True);

            using var reader = new FileKeyStore(fx.Root);
            var loaded = reader.Get<PreKeyPair>("7")!;
            Assert.That(loaded.KeyId, Is.EqualTo(7u));
            Assert.That(loaded.Public, Is.EqualTo(key.Public));
            Assert.That(loaded.Private, Is.EqualTo(key.Private));
        }

        [Test]
        public void Get_Missing_ReturnsNull()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);
            Assert.That(store.Get<PreKeyPair>("404"), Is.Null);
        }

        [Test]
        public void SetNull_DeletesTheFile()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);
            store.Set("1", Key(1));
            var file = fx.PathTo("pre-key", "1.json");
            Assert.That(File.Exists(file), Is.True);

            store.Set<PreKeyPair>("1", null);

            Assert.That(File.Exists(file), Is.False, "the key file must be removed");
            Assert.That(store.Get<PreKeyPair>("1"), Is.Null, "cached entry must be gone too");
            using var fresh = new FileKeyStore(fx.Root);
            Assert.That(fresh.Get<PreKeyPair>("1"), Is.Null, "and it must not come back from disk");
        }

        [Test]
        public void SetNull_ForUnknownKey_IsANoOp()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);
            Assert.That(() => { store.Set<PreKeyPair>("never-existed", null); }, Throws.Nothing);
            Assert.That(store.Get<PreKeyPair>("never-existed"), Is.Null);
        }

        [Test]
        public void SetNull_AlsoRemovesLegacyPrefixedFile()
        {
            using var fx = TestFixtures.Copy("Signal/OneToOne");
            using var store = new FileKeyStore(fx.Root);
            var legacy = fx.PathTo("session", "session-27665245067.0.json");
            Assert.That(File.Exists(legacy), Is.True);

            store.Set<SessionRecord>("27665245067.0", null);

            Assert.That(File.Exists(legacy), Is.False);
            Assert.That(store.Get<SessionRecord>("27665245067.0"), Is.Null, "the legacy file must not be resurrected by the rename-on-read logic");
        }

        [Test]
        public void DeleteThenSetAgain_Works()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);
            store.Set("1", Key(1));
            store.Set<PreKeyPair>("1", null);
            var again = Key(1);
            store.Set("1", again);
            Assert.That(store.Get<PreKeyPair>("1")!.Public, Is.EqualTo(again.Public));
        }

        [Test]
        public void Set_Overwrites()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);
            store.Set("1", Key(1));
            var replacement = Key(1);
            store.Set("1", replacement);

            using var fresh = new FileKeyStore(fx.Root);
            Assert.That(fresh.Get<PreKeyPair>("1")!.Public, Is.EqualTo(replacement.Public));
        }

        [Test]
        public void Range_SkipsMissingAndKeepsRequestOrder()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);
            foreach (var id in new uint[] { 1, 2, 4 }) store.Set(id.ToString(), Key(id));

            var range = store.Range<PreKeyPair>(["4", "3", "1", "2"]);

            Assert.That(range.Select(k => k.KeyId), Is.EqualTo(new uint[] { 4, 1, 2 }));
        }

        [Test, Ignore("Known bug: FileKeyStore.Get(ids) maps missing ids to null entries; MemoryKeyStore and Baileys' keys.get omit them.")]
        public void GetMany_OmitsMissingKeys()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);
            store.Set("1", Key(1));
            Assert.That(store.Get<PreKeyPair>(new List<string> { "1", "2" }).Keys, Is.EqualTo(new[] { "1" }));
        }

        [Test]
        public void KeyIdsWithSlashesAndColons_AreMappedToDoubleUnderscore()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);
            var id = "120363264521029662@g.us::27665245067.91";

            store.Set(id, new SenderKeyRecord());

            Assert.That(File.Exists(fx.PathTo("sender-key", "120363264521029662@g.us__27665245067.91.json")), Is.True);
            using var fresh = new FileKeyStore(fx.Root);
            Assert.That(fresh.Get<SenderKeyRecord>(id), Is.Not.Null);
        }

        [Test]
        public void Get_ReadsBaileysJsBufferFormat()
        {
            using var fx = TestFixtures.Copy("Signal/CreateSession");
            using var store = new FileKeyStore(fx.Root);

            var preKey = store.Get<PreKeyPair>("7")!;

            Assert.That(preKey.Private, Has.Length.EqualTo(32));
            Assert.That(preKey.Public, Has.Length.EqualTo(32));
            Assert.That(Convert.ToBase64String(preKey.Public), Is.EqualTo("wYzlG2xHEAjreQgAMcyShDCNWlEZOu+pb5fdUq70WAg="));
        }

        [Test]
        public void Get_ReadsLegacyPubKeyPrivKeyNamesAndRenamesTheFile()
        {
            using var fx = TestFixtures.Copy("Signal/OneToOne");
            using var store = new FileKeyStore(fx.Root);

            var record = store.Get<SessionRecord>("27665245067.0")!;

            Assert.That(record, Is.Not.Null);
            Assert.That(record.Sessions, Is.Not.Empty);
            Assert.That(File.Exists(fx.PathTo("session", "27665245067.0.json")), Is.True);
            Assert.That(File.Exists(fx.PathTo("session", "session-27665245067.0.json")), Is.False);
        }

        [Test]
        public void TypeWithoutFolderPrefix_IsRejected()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);
            Assert.That(() => { store.Get<string>("x"); }, Throws.TypeOf<NotSupportedException>());
        }

        [Test]
        public void ConcurrentWritersAndReaders_DoNotCorruptKeys()
        {
            using var fx = TestFixtures.Empty();
            using var store = new FileKeyStore(fx.Root);

            Parallel.For(0, 64, i =>
            {
                store.Set(i.ToString(), Key((uint)i));
                Assert.That(store.Get<PreKeyPair>(i.ToString())!.KeyId, Is.EqualTo((uint)i));
            });

            using var fresh = new FileKeyStore(fx.Root);
            var all = fresh.Range<PreKeyPair>(Enumerable.Range(0, 64).Select(i => i.ToString()).ToList());
            Assert.That(all, Has.Length.EqualTo(64));
        }

        [Test]
        public void FixtureCopy_IsIsolatedPerTest()
        {
            using var a = TestFixtures.Copy("Signal/OneToOne");
            using var b = TestFixtures.Copy("Signal/OneToOne");
            Assert.That(a.Root, Is.Not.EqualTo(b.Root));
            File.Delete(a.PathTo("creds.json"));
            Assert.That(File.Exists(b.PathTo("creds.json")), Is.True);
        }
    }
}
