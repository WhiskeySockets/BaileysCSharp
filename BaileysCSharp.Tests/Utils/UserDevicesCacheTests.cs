using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Utils;
using Microsoft.Extensions.Time.Testing;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>The usync device cache (5 minute TTL) and the cache part of the devices notification handler.</summary>
    public class UserDevicesCacheTests
    {
        private static FullJid Dev(string user, uint device, string server = "s.whatsapp.net") => new() { User = user, Device = device, Server = server };

        private static DeviceNotificationEntry Entry(string user, uint device, string server = "s.whatsapp.net")
            => new(JidUtils.JidEncode(user, server, device), user, server, device);

        private static async Task<UserDevicesCache> Seeded(FakeTimeProvider time, params (string user, uint[] devices)[] users)
        {
            var cache = new UserDevicesCache(time);
            await cache.SetManyAsync(users.Select(u => new KeyValuePair<string, FullJid[]>(u.user, u.devices.Select(d => Dev(u.user, d)).ToArray())));
            return cache;
        }

        private static uint?[] Devices(UserDevicesCache cache, string user)
            => cache.TryGet(user, out var list) ? list.Select(d => d.Device).ToArray() : [];

        [Test]
        public async Task Entries_ExpireAfterFiveMinutes()
        {
            var time = new FakeTimeProvider();
            using var cache = await Seeded(time, ("27111", [0, 1]));

            time.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
            Assert.That(cache.TryGet("27111", out _), Is.True);

            time.Advance(TimeSpan.FromSeconds(2));
            Assert.That(cache.TryGet("27111", out _), Is.False);
        }

        [Test]
        public async Task TryGet_ReturnsACopy()
        {
            using var cache = await Seeded(new FakeTimeProvider(), ("27111", [0, 1]));
            cache.TryGet("27111", out var first);
            first[0] = Dev("evil", 9);
            cache.TryGet("27111", out var second);
            Assert.That(second[0].User, Is.EqualTo("27111"));
        }

        [Test]
        public async Task Update_DropsTheUser()
        {
            using var cache = await Seeded(new FakeTimeProvider(), ("27111", [0, 1]), ("27222", [0]));
            await cache.ApplyNotificationAsync("update", "h", [Entry("27111", 1)]);
            Assert.That(cache.TryGet("27111", out _), Is.False);
            Assert.That(cache.TryGet("27222", out _), Is.True);
        }

        [Test]
        public async Task Add_AppendsToACachedList_ReplacingARepeatedDevice()
        {
            using var cache = await Seeded(new FakeTimeProvider(), ("27111", [0, 1]));
            await cache.ApplyNotificationAsync("add", "h", [Entry("27111", 2), Entry("27111", 1)]);
            Assert.That(Devices(cache, "27111"), Is.EquivalentTo(new uint?[] { 0, 1, 2 }));
        }

        [Test]
        public async Task Add_WithoutACachedBaseline_IsDeferredToTheNextUsync()
        {
            using var cache = new UserDevicesCache();
            await cache.ApplyNotificationAsync("add", "h", [Entry("27111", 2)]);
            Assert.That(cache.TryGet("27111", out _), Is.False, "a partial list must not look authoritative");
        }

        [Test]
        public async Task Remove_DropsDevices_DeletesTheirSessions_AndEmptiesTheEntry()
        {
            using var cache = await Seeded(new FakeTimeProvider(), ("27111", [0, 1, 2]), ("27222", [0]));
            var deleted = new List<string>();

            await cache.ApplyNotificationAsync("remove", "h", [Entry("27111", 1), Entry("27222", 0)], jids => { deleted.AddRange(jids); return Task.CompletedTask; });

            Assert.That(Devices(cache, "27111"), Is.EquivalentTo(new uint?[] { 0, 2 }));
            Assert.That(cache.TryGet("27222", out _), Is.False, "last device removed, entry dropped");
            Assert.That(deleted, Is.EquivalentTo(new[] { "27111:1@s.whatsapp.net", "27222@s.whatsapp.net" }));
        }

        [Test]
        public async Task Remove_DeletesSessionsEvenWithoutACachedBaseline()
        {
            using var cache = new UserDevicesCache();
            var deleted = new List<string>();
            await cache.ApplyNotificationAsync("remove", null, [Entry("27111", 3)], jids => { deleted.AddRange(jids); return Task.CompletedTask; });
            Assert.That(deleted, Is.EqualTo(new[] { "27111:3@s.whatsapp.net" }));
        }

        [Test]
        public async Task Notifications_AndRefreshes_AreSerialised()
        {
            using var cache = await Seeded(new FakeTimeProvider(), ("27111", [0]));
            var tasks = Enumerable.Range(1, 40).Select(i => i % 2 == 0
                ? cache.ApplyNotificationAsync("add", null, [Entry("27111", (uint)i)])
                : cache.SetManyAsync([new KeyValuePair<string, FullJid[]>("27999", [Dev("27999", (uint)i)])]));
            await Task.WhenAll(tasks);
            Assert.That(Devices(cache, "27111"), Has.Length.EqualTo(21));
        }

        [Test]
        public void DeviceWithJid_EncodesTheServer()
        {
            Assert.That(DeviceWithJid.From(Dev("123", 0)).Jid, Is.EqualTo("123@s.whatsapp.net"));
            Assert.That(DeviceWithJid.From(Dev("123", 4)).Jid, Is.EqualTo("123:4@s.whatsapp.net"));
            Assert.That(DeviceWithJid.From(Dev("999", 2, "lid")).Jid, Is.EqualTo("999:2@lid"));
        }
    }
}
