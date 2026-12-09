using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>Small guards of chats.ts: fetchPrivacySettings (Boom 502 without the privacy child) and the presence handler (no exceptions on empty or odd content).</summary>
    public class ChatSocketGuardsTests
    {
        private sealed class Fixture : IDisposable
        {
            public WASocket Socket { get; }
            public List<PresenceModel> Presences { get; } = [];
            private readonly SocketConfig config;
            private readonly IDisposable tap;

            public Fixture()
            {
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = "27000000001:3@s.whatsapp.net", LID = "9000000001:3@lid" };
                config = new SocketConfig
                {
                    SessionName = "guards-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = new InMemorySignalKeyStore() },
                    Logger = new DefaultLogger { Level = LogLevel.Fatal },
                    TransportFactory = () => new FakeTransport(),
                };
                Socket = new WASocket(config);
                tap = Socket.EV.OnSync(BaileysEvents.PresenceUpdate, (PresenceModel m) => Presences.Add(m));
            }

            public void Dispose()
            {
                tap.Dispose();
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static BinaryNode Node(string tag, string? from, params BinaryNode[] children)
        {
            var node = new BinaryNode(tag, children);
            if (from != null) node.attrs["from"] = from;
            return node;
        }

        // ------------------------------------------------------------------ fetchPrivacySettings

        [Test]
        public void PrivacyResult_WithoutThePrivacyChild_FailsWith502()
        {
            var ex = Assert.Throws<Boom>(() => ChatSocket.ParsePrivacySettings(new BinaryNode("iq", new BinaryNode("something_else"))));
            Assert.That(ex!.Data.StatusCode, Is.EqualTo(502));

            var empty = Assert.Throws<Boom>(() => ChatSocket.ParsePrivacySettings(new BinaryNode("iq")));
            Assert.That(empty!.Data.StatusCode, Is.EqualTo(502));
        }

        [Test]
        public void PrivacyResult_IsReducedToCategories_EvenWhenPrivacyIsNotTheFirstChild()
        {
            var category = new BinaryNode("category");
            category.attrs["name"] = "last";
            category.attrs["value"] = "contacts";
            var result = new BinaryNode("iq", new BinaryNode("other"), new BinaryNode("privacy", category));

            Assert.That(ChatSocket.ParsePrivacySettings(result), Is.EqualTo(new Dictionary<string, string> { ["last"] = "contacts" }));
        }

        // ------------------------------------------------------------------ presence

        [Test]
        public async Task Presence_ChatstateWithEmptyContent_DoesNotThrow_AndEmitsNothing()
        {
            using var f = new Fixture();
            Assert.DoesNotThrowAsync(() => f.Socket.HandlePresenceUpdate(Node("chatstate", "27123456789@s.whatsapp.net")));
            Assert.DoesNotThrowAsync(() => f.Socket.HandlePresenceUpdate(new BinaryNode("chatstate") { attrs = { ["from"] = "27123456789@s.whatsapp.net" }, content = Array.Empty<BinaryNode>() }));
            Assert.DoesNotThrowAsync(() => f.Socket.HandlePresenceUpdate(new BinaryNode("chatstate") { attrs = { ["from"] = "27123456789@s.whatsapp.net" }, content = new byte[] { 1 } }));
            Assert.DoesNotThrowAsync(() => f.Socket.HandlePresenceUpdate(Node("chatstate", "27123456789@s.whatsapp.net", new BinaryNode("garbage"))));
            await Task.CompletedTask;
            Assert.That(f.Presences, Is.Empty);
        }

        [Test]
        public async Task Presence_ChatstateComposing_IsEmitted_AndRecordingMediaMapsToRecording()
        {
            using var f = new Fixture();
            await f.Socket.HandlePresenceUpdate(Node("chatstate", "g@g.us", new BinaryNode("composing")) );
            var recording = new BinaryNode("composing"); recording.attrs["media"] = "audio";
            var node = Node("chatstate", "g@g.us", recording);
            node.attrs["participant"] = "p@s.whatsapp.net";
            await f.Socket.HandlePresenceUpdate(node);

            Assert.That(f.Presences, Has.Count.EqualTo(2));
            Assert.That(f.Presences[0].Presences["g@g.us"].LastKnownPresence, Is.EqualTo(WAPresence.Composing));
            Assert.That(f.Presences[1].Presences["p@s.whatsapp.net"].LastKnownPresence, Is.EqualTo(WAPresence.Recording));
        }

        [Test]
        public async Task Presence_LastSeenDenyOrMissing_IsNull_AndANumberIsParsed()
        {
            using var f = new Fixture();
            var deny = new BinaryNode("presence"); deny.attrs["from"] = "a@s.whatsapp.net"; deny.attrs["last"] = "deny";
            var none = new BinaryNode("presence"); none.attrs["from"] = "b@s.whatsapp.net"; none.attrs["type"] = "unavailable";
            var seen = new BinaryNode("presence"); seen.attrs["from"] = "c@s.whatsapp.net"; seen.attrs["last"] = "1800000000";

            await f.Socket.HandlePresenceUpdate(deny);
            await f.Socket.HandlePresenceUpdate(none);
            await f.Socket.HandlePresenceUpdate(seen);

            Assert.That(f.Presences.Select(p => p.Presences.Values.Single().LastSeen), Is.EqualTo(new ulong?[] { null, null, 1800000000UL }));
            Assert.That(f.Presences[1].Presences.Values.Single().LastKnownPresence, Is.EqualTo(WAPresence.Unavailable));
        }

        [Test]
        public void SocketStartsWithTheDefaultMediaHost()
        {
            using var f = new Fixture();
            Assert.That(f.Socket.MediaHost, Is.EqualTo(MediaMessageUtil.DefaultMediaHost));
        }
    }
}
