using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.LibSignal;

namespace BaileysCSharp.Tests.Auth
{
    public class MemoryKeyStoreTests
    {
        private static PreKeyPair Key(uint id) => new(id, Curve.GenerateKeyPair());

        [Test]
        public void SetThenGet_ReturnsTheSameInstance()
        {
            var store = new MemoryKeyStore();
            var key = Key(1);
            store.Set("1", key);
            Assert.That(store.Get<PreKeyPair>("1"), Is.SameAs(key));
        }

        [Test]
        public void Get_Missing_ReturnsNull()
        {
            Assert.That(new MemoryKeyStore().Get<PreKeyPair>("nope"), Is.Null);
        }

        [Test]
        public void Get_WithDifferentType_ReturnsNull()
        {
            var store = new MemoryKeyStore();
            store.Set("1", Key(1));
            Assert.That(store.Get<AppStateSyncVersion>("1"), Is.Null);
        }

        [Test]
        public void Set_Overwrites()
        {
            var store = new MemoryKeyStore();
            store.Set("1", Key(1));
            var replacement = Key(2);
            store.Set("1", replacement);
            Assert.That(store.Get<PreKeyPair>("1"), Is.SameAs(replacement));
        }

        [Test]
        public void SetNull_Deletes()
        {
            var store = new MemoryKeyStore();
            store.Set("1", Key(1));
            store.Set<PreKeyPair>("1", null);
            Assert.That(store.Get<PreKeyPair>("1"), Is.Null);
            Assert.That(store.Range<PreKeyPair>(["1"]), Is.Empty);
            Assert.That(store.Get<PreKeyPair>(new List<string> { "1" }), Is.Empty);
        }

        [Test]
        public void GetMany_ReturnsOnlyFoundKeys()
        {
            var store = new MemoryKeyStore();
            store.Set("1", Key(1));
            store.Set("3", Key(3));

            var result = store.Get<PreKeyPair>(new List<string> { "1", "2", "3" });

            Assert.That(result.Keys, Is.EquivalentTo(new[] { "1", "3" }));
            Assert.That(store.Get<PreKeyPair>(new[] { "1", "3" }), Has.Count.EqualTo(2), "array overload");
        }

        [Test]
        public void Range_ReturnsFoundKeysInRequestOrder()
        {
            var store = new MemoryKeyStore();
            foreach (var id in new uint[] { 1, 2, 4 }) store.Set(id.ToString(), Key(id));

            var range = store.Range<PreKeyPair>(["4", "3", "1", "2"]);

            Assert.That(range.Select(k => k.KeyId), Is.EqualTo(new uint[] { 4, 1, 2 }));
        }
    }
}
