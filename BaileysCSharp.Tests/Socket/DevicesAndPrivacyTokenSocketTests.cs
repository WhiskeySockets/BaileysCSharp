using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Microsoft.Extensions.Time.Testing;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// The notification handlers and the cache / address logic of the real socket object graph (no network): devices notifications,
    /// privacy_token notifications, cached device enumeration and the PN / LID addressing of devices.
    /// </summary>
    public class DevicesAndPrivacyTokenSocketTests
    {
        private const string MePn = "27000000001:3@s.whatsapp.net";
        private const string MeLid = "9000000001:3@lid";
        private const string PeerPn = "27123456789@s.whatsapp.net";
        private const string PeerLid = "150641817182376@lid";

        private sealed class Fixture : IDisposable
        {
            public FakeTimeProvider Time { get; } = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
            public InMemorySignalKeyStore Keys { get; } = new();
            public WASocket Socket { get; }
            private readonly SocketConfig _config;

            public Fixture()
            {
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                _config = new SocketConfig
                {
                    SessionName = "devtc-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = Keys },
                    Logger = new DefaultLogger { Level = LogLevel.Fatal },
                    TransportFactory = () => new FakeTransport(),
                    TimeProvider = Time,
                };
                Socket = new WASocket(_config);
            }

            public async Task MapAsync(string pn, string lid)
            {
                var pnUser = pn.Split('@')[0];
                var lidUser = lid.Split('@')[0];
                await Keys.SetOneAsync(SignalKeyTypes.LidMapping, pnUser, lidUser);
                await Keys.SetOneAsync(SignalKeyTypes.LidMapping, lidUser + "_reverse", pnUser);
            }

            public void Dispose()
            {
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(_config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static BinaryNode Devices(string from, string tag, string hash, params string[] jids)
        {
            var children = jids.Select(j => { var d = new BinaryNode("device"); d.attrs["jid"] = j; return d; }).ToArray();
            var child = new BinaryNode(tag, children);
            child.attrs["device_hash"] = hash;
            var node = new BinaryNode("notification", child);
            node.attrs["from"] = from;
            node.attrs["type"] = "devices";
            return node;
        }

        private static async Task Cache(Fixture f, string user, params uint[] devices)
            => await f.Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>(user,
                devices.Select(d => new FullJid { User = user, Device = d, Server = "s.whatsapp.net" }).ToArray())]);

        private static uint?[] Cached(Fixture f, string user)
            => f.Socket.UserDevices.TryGet(user, out var l) ? l.Select(d => d.Device).ToArray() : [];

        // ------------------------------------------------------------ devices notification

        [Test]
        public async Task DevicesNotification_Add_UpdatesTheCachedList()
        {
            using var f = new Fixture();
            await Cache(f, "27123456789", 0, 1);
            await f.Socket.HandleDevicesNotification(Devices(PeerPn, "add", "h1", "27123456789:2@s.whatsapp.net"));
            Assert.That(Cached(f, "27123456789"), Is.EquivalentTo(new uint?[] { 0, 1, 2 }));
        }

        [Test]
        public async Task DevicesNotification_Remove_DropsTheDeviceAndItsSession()
        {
            using var f = new Fixture();
            await Cache(f, "27123456789", 0, 1, 2);
            await f.Keys.SetOneAsync(SignalKeyTypes.Session, "27123456789.1", new BaileysCSharp.Core.Signal.LibSignal.SessionRecord());

            await f.Socket.HandleDevicesNotification(Devices(PeerPn, "remove", "h2", "27123456789:1@s.whatsapp.net"));

            Assert.That(Cached(f, "27123456789"), Is.EquivalentTo(new uint?[] { 0, 2 }));
            Assert.That(await f.Keys.GetOneAsync(SignalKeyTypes.Session, "27123456789.1"), Is.Null);
        }

        [Test]
        public async Task DevicesNotification_Update_InvalidatesTheUser()
        {
            using var f = new Fixture();
            await Cache(f, "27123456789", 0, 1);
            await f.Socket.HandleDevicesNotification(Devices(PeerPn, "update", "h3", "27123456789:1@s.whatsapp.net"));
            Assert.That(f.Socket.UserDevices.TryGet("27123456789", out _), Is.False);
        }

        [Test]
        public async Task DevicesNotification_WithoutChildOrDevices_IsIgnored()
        {
            using var f = new Fixture();
            await Cache(f, "27123456789", 0, 1);

            var empty = new BinaryNode("notification");
            empty.attrs["from"] = PeerPn;
            await f.Socket.HandleDevicesNotification(empty);
            await f.Socket.HandleDevicesNotification(Devices(PeerPn, "add", "h"));

            Assert.That(Cached(f, "27123456789"), Is.EquivalentTo(new uint?[] { 0, 1 }));
        }

        // ------------------------------------------------------------ cached enumeration and addressing

        [Test]
        public async Task GetUSyncDevices_ServedFromTheCache_WithoutAQuery()
        {
            using var f = new Fixture();
            await Cache(f, "27123456789", 0, 4);

            var devices = await f.Socket.GetUSyncDevices([PeerPn], true, false);

            Assert.That(devices.Select(d => d.Jid), Is.EqualTo(new[] { "27123456789@s.whatsapp.net", "27123456789:4@s.whatsapp.net" }));
        }

        [Test]
        public async Task GetUSyncDevices_CacheExpiresAfterFiveMinutes()
        {
            using var f = new Fixture();
            await Cache(f, "27123456789", 0);
            Assert.That(await f.Socket.GetUSyncDevices([PeerPn], true, false), Has.Count.EqualTo(1));

            f.Time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

            // expired: the lookup goes to usync, which fails on the unconnected socket (it is not answered from the cache)
            Assert.CatchAsync<Exception>(async () => await f.Socket.GetUSyncDevices([PeerPn], true, false).WaitAsync(TimeSpan.FromSeconds(10)));
        }

        [Test]
        public async Task GetUSyncDevices_ExplicitDeviceJids_NeedNoLookup()
        {
            using var f = new Fixture();
            var devices = await f.Socket.GetUSyncDevices(["27123456789:7@s.whatsapp.net", "150641817182376:2@lid"], false, false);
            Assert.That(devices.Select(d => d.Jid), Is.EqualTo(new[] { "27123456789:7@s.whatsapp.net", "150641817182376:2@lid" }));
        }

        [Test]
        public async Task GetUSyncDevices_CachedLidUser_KeepsTheLidServer()
        {
            using var f = new Fixture();
            await f.Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("150641817182376",
                [new FullJid { User = "150641817182376", Device = 0, Server = "lid" }, new FullJid { User = "150641817182376", Device = 5, Server = "lid" }])]);

            var devices = await f.Socket.GetUSyncDevices([PeerLid], true, false);

            Assert.That(devices.Select(d => d.Jid), Is.EqualTo(new[] { "150641817182376@lid", "150641817182376:5@lid" }));
        }

        [Test]
        public void DeviceJid_PrefersTheDevicesOwnJid_ElseTheConversationServer()
        {
            Assert.That(MessagesSendSocket.DeviceJid(new DeviceWithJid { User = "9", Device = 2, Server = "lid", Jid = "9:2@lid" }, false), Is.EqualTo("9:2@lid"));
            Assert.That(MessagesSendSocket.DeviceJid(new JidWithDevice { User = "9", Device = 2 }, false), Is.EqualTo("9:2@s.whatsapp.net"));
            Assert.That(MessagesSendSocket.DeviceJid(new JidWithDevice { User = "9", Device = 2 }, true), Is.EqualTo("9:2@lid"));
            Assert.That(MessagesSendSocket.DeviceJid(new JidWithDevice { User = "9" }, false), Is.EqualTo("9@s.whatsapp.net"));
        }

        // ------------------------------------------------------------ privacy_token notification

        private static BinaryNode PrivacyToken(string from, string? senderLid, string t, byte[] token)
        {
            var tok = new BinaryNode("token", token);
            tok.attrs["type"] = "trusted_contact";
            tok.attrs["t"] = t;
            tok.attrs["jid"] = MePn; // in notifications this is our own device
            var node = new BinaryNode("notification", new BinaryNode("tokens", tok));
            node.attrs["from"] = from;
            node.attrs["type"] = "privacy_token";
            if (senderLid != null) node.attrs["sender_lid"] = senderLid;
            return node;
        }

        [Test]
        public async Task PrivacyTokenNotification_StoresUnderTheSenderLidAttribute()
        {
            using var f = new Fixture();
            await f.Socket.HandlePrivacyTokenNotification(PrivacyToken(PeerPn, PeerLid, "1799999999", [1, 2, 3]));

            var entry = await f.Keys.GetOneAsync(SignalKeyTypes.TcToken, PeerLid);
            Assert.That(entry!.Token, Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(entry.Timestamp, Is.EqualTo("1799999999"));
        }

        [Test]
        public async Task PrivacyTokenNotification_WithoutSenderLid_UsesTheMappedLid()
        {
            using var f = new Fixture();
            await f.MapAsync(PeerPn, PeerLid);
            await f.Socket.HandlePrivacyTokenNotification(PrivacyToken(PeerPn, null, "1799999999", [4]));
            Assert.That((await f.Keys.GetOneAsync(SignalKeyTypes.TcToken, PeerLid))!.Token, Is.EqualTo(new byte[] { 4 }));
        }

        [Test]
        public async Task PrivacyTokenNotification_WithoutAnyMapping_UsesThePn()
        {
            using var f = new Fixture();
            await f.Socket.HandlePrivacyTokenNotification(PrivacyToken(PeerPn, null, "1799999999", [5]));
            Assert.That((await f.Keys.GetOneAsync(SignalKeyTypes.TcToken, PeerPn))!.Token, Is.EqualTo(new byte[] { 5 }));
        }

        [Test]
        public async Task PrivacyTokenNotification_IndexesTheStorageJid()
        {
            using var f = new Fixture();
            await f.Socket.HandlePrivacyTokenNotification(PrivacyToken(PeerPn, PeerLid, "1799999999", [1]));
            f.Time.Advance(TcTokenIndex.SaveDelay + TimeSpan.FromSeconds(1));
            Assert.That(SpinWait.SpinUntil(() => TcTokenUtils.ReadIndexAsync(f.Keys).GetAwaiter().GetResult().Contains(PeerLid), TimeSpan.FromSeconds(5)), Is.True);
        }

        // ------------------------------------------------------------ prop flags

        [Test]
        public void ServerProps_DefaultToNoTokensOn1to1()
        {
            using var f = new Fixture();
            Assert.That(f.Socket.ServerProps.PrivacyTokenOn1to1, Is.False);
            Assert.That(f.Socket.ServerProps.LidTrustedTokenIssueToLid, Is.False);
        }

        // ------------------------------------------------------------ reporting token on a 1:1 send

        [Test]
        public void AttachReportingToken_OneToOne_NoParticipant_DoesNotThrow_AndAddsTheNode()
        {
            using var f = new Fixture();
            var message = new Proto.Message
            {
                Conversation = "hi",
                MessageContextInfo = new Proto.MessageContextInfo { MessageSecret = Google.Protobuf.ByteString.CopyFrom(new byte[32]) }
            };
            var content = new List<BinaryNode>();
            var options = new BaileysCSharp.Core.Types.Sending.MessageRelayOptions { MessageID = "3EB0TEST" }; // Participant stays null

            f.Socket.AttachReportingToken(content, message, options, PeerLid, false, false);

            Assert.That(content.Select(n => n.tag), Is.EqualTo(new[] { "reporting" }));
        }

        [Test]
        public void AttachReportingToken_WithParticipant_AndRetry_Skips()
        {
            using var f = new Fixture();
            var message = new Proto.Message { Conversation = "hi", MessageContextInfo = new Proto.MessageContextInfo { MessageSecret = Google.Protobuf.ByteString.CopyFrom(new byte[32]) } };
            var content = new List<BinaryNode>();
            var options = new BaileysCSharp.Core.Types.Sending.MessageRelayOptions { MessageID = "A", Participant = new BaileysCSharp.Core.Types.Sending.MessageParticipant { Jid = PeerPn } };
            f.Socket.AttachReportingToken(content, message, options, PeerPn, false, true);
            Assert.That(content, Is.Empty);
            f.Socket.AttachReportingToken(content, message, options, PeerPn, false, false);
            Assert.That(content, Has.Count.EqualTo(1));
        }
    }
}
