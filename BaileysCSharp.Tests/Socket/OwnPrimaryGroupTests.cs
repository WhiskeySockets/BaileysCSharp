using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Signal;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// A LID group whose members are another user and my own primary phone: the primary must be able to read both the first send and a
    /// <c>sendToAll</c> retry resend (the retry receipt of a primary device has no device suffix). Real Signal sessions, real socket, fake server.
    /// </summary>
    public class OwnPrimaryGroupTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        private const string MePn = "27000000001:15@s.whatsapp.net";
        private const string MeLid = "9000000001:15@lid";
        private const string OwnPrimary = "9000000001@lid";
        private const string PeerUser = "150641817182376";
        private const string Group = "120363000000000002@g.us";

        private sealed class TestSocket : WASocket
        {
            public TestSocket(SocketConfig config) : base(config) { }
            public SignalRepository Repo => Repository;
        }

        private sealed class Rig : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public FakeWaServer Server { get; }
            public TestSocket Socket { get; }
            public Party Primary { get; } = Party.Create();
            public Dictionary<string, Party> Peers { get; } = new();
            public SignalRepository PrimaryRepo { get; }
            private readonly SocketConfig config;
            private readonly CancellationTokenSource stop = new();
            public int UsyncQueries;
            public List<string> KeyFetches { get; } = new();
            public string[] ServerOwnDevices = ["0", "15"];

            public Rig(string? ownParticipant = "9000000001@lid")
            {
                Server = new FakeWaServer(Transport);
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                creds.Account = new BaileysCSharp.Core.Auth.Account { Details = [1], AccountSignature = [2], AccountSignatureKey = [3], DeviceSignature = [4] };
                var participants = new List<GroupParticipantModel> { new() { ID = PeerUser + "@lid" } };
                if (ownParticipant != null) participants.Add(new GroupParticipantModel { ID = ownParticipant });
                var group = new GroupMetadataModel { ID = Group, AddressingMode = "lid", Participants = participants.ToArray() };
                config = new SocketConfig
                {
                    SessionName = "own-primary-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = new InMemorySignalKeyStore() },
                    Logger = Quiet,
                    TransportFactory = () => Transport,
                    NoiseCertificateRoot = Server.Root,
                    DefaultQueryTimeoutMs = 5000,
                    CachedGroupMetadata = (jid, _) => Task.FromResult<GroupMetadataModel?>(jid == Group ? group : null),
                };
                Socket = new TestSocket(config);
                PrimaryRepo = new SignalRepository(Primary.Auth);
            }

            /// <summary>Answers usync device queries: the peer has 0, 74, 75, 76; the own account has the primary and the sending device.</summary>
            private async Task RespondToUsync(CancellationToken token)
            {
                var done = new HashSet<string>();
                while (!token.IsCancellationRequested)
                {
                    foreach (var iq in Server.Received.Where(n => n.tag == "iq" && n.content is BinaryNode[] c && c.Any(x => x.tag == "usync")).ToList())
                    {
                        var id = iq.getattr("id")!;
                        if (!done.Add(id)) continue;
                        Interlocked.Increment(ref UsyncQueries);
                        var users = ((BinaryNode[])((BinaryNode[])iq.content!).First(x => x.tag == "usync").content!).First(x => x.tag == "list").content as BinaryNode[] ?? [];
                        var list = new List<BinaryNode>();
                        foreach (var user in users)
                        {
                            var jid = user.getattr("jid")!;
                            var u = JidUtils.JidDecode(jid)!.User;
                            var ids = u == "9000000001" ? ServerOwnDevices : ["0", "74", "75", "76"];
                            var devs = ids.Select(d => d == "0" ? new BinaryNode("device") { attrs = { ["id"] = d } } : new BinaryNode("device") { attrs = { ["id"] = d, ["key-index"] = "1" } }).ToArray();
                            list.Add(new BinaryNode("user", new BinaryNode("devices", new BinaryNode("device-list", devs))) { attrs = { ["jid"] = jid } });
                        }
                        var reply = new BinaryNode("iq", new BinaryNode("usync", new BinaryNode("result", new BinaryNode("devices")), new BinaryNode("list", list.ToArray())) { attrs = { ["context"] = "message", ["mode"] = "query", ["last"] = "true", ["index"] = "0", ["sid"] = "s" } })
                        { attrs = { ["type"] = "result", ["id"] = id, ["from"] = "s.whatsapp.net" } };
                        Server.Send(reply);
                    }

                    foreach (var iq in Server.Received.Where(n => n.tag == "iq" && n.getattr("xmlns") == "encrypt" && n.getattr("type") == "get").ToList())
                    {
                        var id = iq.getattr("id")!;
                        if (!done.Add(id)) continue;
                        var users = Children(Children(iq).First(x => x.tag == "key")).Where(x => x.tag == "user").ToList();
                        var list = new List<BinaryNode>();
                        foreach (var user in users)
                        {
                            var jid = user.getattr("jid")!;
                            lock (KeyFetches) KeyFetches.Add(jid);
                            var party = jid == OwnPrimary ? Primary : Peers[jid];
                            var b = party.Bundle();
                            static byte[] Id(uint value) => [(byte)(value >> 16), (byte)(value >> 8), (byte)value];
                            var regId = b.RegistrationId;
                            list.Add(new BinaryNode("user",
                                new BinaryNode("registration", new[] { (byte)(regId >> 24), (byte)(regId >> 16), (byte)(regId >> 8), (byte)regId }),
                                new BinaryNode("type", Constants.KEY_BUNDLE_TYPE),
                                new BinaryNode("identity", b.IdentityKey[1..]),
                                new BinaryNode("skey", new BinaryNode("id", Id(b.SignedPreKey.KeyId)), new BinaryNode("value", b.SignedPreKey.Public[1..]), new BinaryNode("signature", b.SignedPreKey.Signature)),
                                new BinaryNode("key", new BinaryNode("id", Id(b.PreKey.KeyId)), new BinaryNode("value", b.PreKey.Public[1..]))) { attrs = { ["jid"] = jid } });
                        }
                        Server.Send(new BinaryNode("iq", new BinaryNode("list", list.ToArray())) { attrs = { ["type"] = "result", ["id"] = id, ["from"] = "s.whatsapp.net" } });
                    }

                    try { await Task.Delay(10, token); } catch (OperationCanceledException) { }
                }
            }

            public async Task ConnectAsync()
            {
                var connect = Socket.ConnectAsync();
                var handshake = Server.HandshakeAsync();
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
                _ = Task.Run(() => RespondToUsync(stop.Token));
            }

            public async Task WithSessionsAsync()
            {
                await Socket.Repo.InjectE2ESessionAsync(OwnPrimary, Primary.Bundle());
                foreach (var d in new[] { "0", "74", "75", "76" })
                {
                    var peer = Party.Create();
                    var jid = d == "0" ? PeerUser + "@lid" : $"{PeerUser}:{d}@lid";
                    Peers[jid] = peer;
                    await Socket.Repo.InjectE2ESessionAsync(jid, peer.Bundle());
                }
            }

            public void Dispose()
            {
                stop.Cancel();
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static BinaryNode[] Children(BinaryNode node) => node.content as BinaryNode[] ?? [];

        /// <summary>The recipients of a stanza: the participants list, plus the single enc of a retry resend.</summary>
        private static List<(string Jid, BinaryNode Enc)> Recipients(BinaryNode stanza)
        {
            var result = new List<(string, BinaryNode)>();
            var participants = Children(stanza).FirstOrDefault(c => c.tag == "participants");
            if (participants != null)
            {
                foreach (var to in Children(participants)) result.Add((to.getattr("jid")!, Children(to).First(c => c.tag == "enc")));
            }
            else if (Children(stanza).FirstOrDefault(c => c.tag == "enc" && c.getattr("type") != "skmsg") is { } enc)
            {
                result.Add((stanza.getattr("participant")!, enc));
            }
            return result;
        }

        private static Message Unpad(byte[] bytes) => Message.Parser.ParseFrom(bytes.UnpadRandomMax16());

        /// <summary>The primary phone reads the stanza: its pairwise enc (a sender key distribution) and then the skmsg.</summary>
        private static async Task<string?> ReadAsPrimary(Rig rig, BinaryNode stanza)
        {
            var mine = Recipients(stanza).FirstOrDefault(r => JidUtils.JidDecode(r.Jid)!.User == "9000000001" && (JidUtils.JidDecode(r.Jid)!.Device ?? 0) == 0);
            Assert.That(mine.Jid, Is.Not.Null, "the primary phone got no pairwise enc: " + string.Join(",", Recipients(stanza).Select(r => r.Jid)));
            var plain = await rig.PrimaryRepo.DecryptMessageAsync(MeLid, mine.Enc.getattr("type")!, (byte[])mine.Enc.content!);
            var message = Unpad(plain);
            Assert.That(message.SenderKeyDistributionMessage, Is.Not.Null);
            await rig.PrimaryRepo.ProcessSenderKeyDistributionMessageAsync(MeLid, message.SenderKeyDistributionMessage);
            var skmsg = Children(stanza).First(c => c.tag == "enc" && c.getattr("type") == "skmsg");
            var group = Unpad(await rig.PrimaryRepo.DecryptGroupMessageAsync(Group, MeLid, (byte[])skmsg.content!));
            return string.IsNullOrEmpty(group.Conversation) ? group.ExtendedTextMessage?.Text : group.Conversation;
        }

        private static BinaryNode RetryReceipt(string id, string participant)
            => new BinaryNode("receipt", new BinaryNode("retry") { attrs = { ["count"] = "1" } })
            { attrs = { ["from"] = Group, ["participant"] = participant, ["id"] = id, ["type"] = "retry", ["t"] = "1800000100" } };

        // the roster of the group: with my account, without it (the live failure), with my phone number, with my sending device
        [TestCase("9000000001@lid")]
        [TestCase(null)]
        [TestCase("27000000001@s.whatsapp.net")]
        [TestCase("9000000001:15@lid")]
        public async Task FirstSend_ReachesTheOwnPrimary_AndItCanRead(string? own)
        {
            using var rig = new Rig(own);
            await rig.ConnectAsync();
            await rig.WithSessionsAsync();

            var sent = (await rig.Socket.SendMessage(Group, new TextMessageContent { Text = "hello", DisableLinkPreview = true }))!;
            var stanza = rig.Server.WaitFor(n => n.tag == "message" && n.getattr("id") == sent.Key.Id, "the stanza");
            var recipients = Recipients(stanza).Select(r => r.Jid).OrderBy(x => x).ToArray();
            Assert.That(recipients, Is.EquivalentTo(new[] { OwnPrimary, PeerUser + "@lid", PeerUser + ":74@lid", PeerUser + ":75@lid", PeerUser + ":76@lid" }));
            Assert.That(await ReadAsPrimary(rig, stanza), Is.EqualTo("hello"));
        }

        [TestCase("9000000001@lid")]
        [TestCase(null)]
        [TestCase("27000000001@s.whatsapp.net")]
        public async Task SendToAllRetry_OfThePrimary_ReachesItAgain_AndItCanRead(string? own)
        {
            using var rig = new Rig(own);
            await rig.ConnectAsync();
            await rig.WithSessionsAsync();

            var sent = (await rig.Socket.SendMessage(Group, new TextMessageContent { Text = "hello", DisableLinkPreview = true }))!;
            var first = rig.Server.WaitFor(n => n.tag == "message" && n.getattr("id") == sent.Key.Id, "the first stanza");

            // the primary phone asks again; its receipt has no device suffix, so everyone gets the message again
            rig.Server.Send(RetryReceipt(sent.Key.Id, "9000000001@lid"));
            var resend = rig.Server.WaitFor(n => n.tag == "message" && n.getattr("id") == sent.Key.Id && !ReferenceEquals(n, first), "the resend");
            var recipients = Recipients(resend).Select(r => r.Jid).OrderBy(x => x).ToArray();
            Assert.That(recipients, Does.Contain(OwnPrimary), "the primary phone is among the resend recipients: " + string.Join(",", recipients));
            Assert.That(recipients, Does.Contain(PeerUser + ":74@lid"));
            Assert.That(await ReadAsPrimary(rig, resend), Is.EqualTo("hello"));
        }
    }
}
