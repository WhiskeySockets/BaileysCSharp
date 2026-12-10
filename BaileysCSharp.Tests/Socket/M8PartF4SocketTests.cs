using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Signal;
using Google.Protobuf;
using Proto;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M8 part F4, socket level: <c>SendGroupHistory</c> (the group direct bundle stanza, the notice, the options, the failures), the retry of a bundle,
    /// <c>ImportGroupHistoryBundle</c> and the automatic import, with the real socket over the fake transport and server. Ported from the upstream
    /// <c>group-history-send.test.ts</c> and <c>group-history-receive.test.ts</c>; the upstream mocks of <c>encryptMessage</c> and <c>sendNode</c> are replaced by
    /// real Signal sessions with peers whose side of the conversation decrypts the bundle.
    /// </summary>
    public class M8PartF4SocketTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        private const string MePn = "27000000001:3@s.whatsapp.net";
        private const string MeLid = "9000000001:3@lid";
        private const string Group = M8PartF4Tests.Group;
        private const string NewMember = "92222@lid";
        private const string OldMember = "93333@lid";
        private const string NewMemberPn = "22222@s.whatsapp.net";

        private static long RealNow => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // ------------------------------------------------------------------ rig

        internal sealed class TestSocket : WASocket
        {
            public List<byte[]> Uploads { get; } = new();
            public List<MediaUploadOptions> UploadOptions { get; } = new();
            public string? DirectPath { get; set; } = "/group-history-path";
            public HttpClient? Http { get; set; }

            public TestSocket(SocketConfig config) : base(config) { }

            protected override async Task<MediaUploadResult> WaUploadToServer(Stream stream, MediaUploadOptions options)
            {
                using var copy = new MemoryStream();
                stream.Position = 0;
                await stream.CopyToAsync(copy);
                lock (Uploads)
                {
                    Uploads.Add(copy.ToArray());
                    UploadOptions.Add(options);
                }

                return new MediaUploadResult { Url = "https://x", DirectPath = DirectPath! };
            }

            protected override HttpClient? GroupHistoryHttpClient => Http;

            public Task Inject(string jid, Party party) => Repository.InjectE2ESessionAsync(jid, party.Bundle());
            public MessageSecretStore Secrets => MessageSecretStore;
            public int PendingCount => PendingAcks.Count;
        }

        internal sealed class Rig : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public FakeWaServer Server { get; }
            public InMemorySignalKeyStore Keys { get; } = new();
            public TestSocket Socket { get; }
            public Dictionary<string, Party> Peers { get; } = new();

            /// <summary>The live roster the server answers a group query with, by the number of the query (1 based).</summary>
            public Func<int, List<GroupParticipantModel>> Roster { get; set; }

            /// <summary>What <see cref="SocketConfig.CachedGroupMetadata"/> returns; null means no cache.</summary>
            public Func<GroupMetadataModel?>? Cache { get; set; }

            public int GroupQueries => groupQueries;
            private int groupQueries;
            private readonly SocketConfig config;
            private readonly CancellationTokenSource stop = new();
            private readonly object sendLock = new();
            private readonly HashSet<string> answered = new();

            public static List<GroupParticipantModel> FullRoster() =>
            [
                new() { ID = "9000000001@lid", ParticipantType = "admin" },
                new() { ID = NewMember, PhoneNumber = NewMemberPn },
                new() { ID = OldMember },
            ];

            public Rig(Action<SocketConfig>? configure = null)
            {
                Roster = _ => FullRoster();
                Server = new FakeWaServer(Transport);
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                creds.Account = new BaileysCSharp.Core.Auth.Account { Details = [1], AccountSignature = [2], AccountSignatureKey = [3], DeviceSignature = [4] };
                config = new SocketConfig
                {
                    SessionName = "m8f4-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = Keys },
                    Logger = Quiet,
                    TransportFactory = () => Transport,
                    NoiseCertificateRoot = Server.Root,
                    DefaultQueryTimeoutMs = 5000,
                    CachedGroupMetadata = (_, _) => Task.FromResult(Cache?.Invoke()),
                };
                configure?.Invoke(config);
                Socket = new TestSocket(config);
            }

            /// <summary>A connected rig with the devices of the group's members cached and a Signal session with each of them.</summary>
            public static async Task<Rig> ConnectedAsync(Action<SocketConfig>? configure = null, bool sessions = true)
            {
                var rig = new Rig(configure);
                var connect = rig.Socket.ConnectAsync();
                var handshake = rig.Server.HandshakeAsync();
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
                rig.StartGroupResponder();
                if (sessions)
                {
                    await rig.Cache_("92222", "lid", 0);
                    await rig.Cache_("93333", "lid", 0);
                    // my own devices: the sending device (3) is never in the list
                    await rig.Cache_("9000000001", "lid", 0, 1);
                    foreach (var jid in new[] { NewMember, OldMember, "9000000001@lid", "9000000001:1@lid" })
                    {
                        rig.Peers[jid] = Party.Create();
                        await rig.Socket.Inject(jid, rig.Peers[jid]);
                    }
                }

                return rig;
            }

            public Task Cache_(string user, string server, params uint[] devices)
                => Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>(user,
                    devices.Select(d => new FullJid { User = user, Device = d, Server = server }).ToArray())]);

            public void Send(BinaryNode node)
            {
                lock (sendLock) Server.Send(node);
            }

            /// <summary>Answers a <c>w:mex</c> query.</summary>
            public void Respond(BinaryNode iq, byte[] payload)
                => Send(new BinaryNode("iq", new BinaryNode("result", payload)) { attrs = { ["id"] = iq.getattr("id")!, ["type"] = "result", ["from"] = "s.whatsapp.net" } });

            /// <summary>Answers the group queries of the socket with <see cref="Roster"/>, like the server does.</summary>
            private void StartGroupResponder()
            {
                _ = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        try
                        {
                            foreach (var query in Server.Received.Where(n => n.tag == "iq" && n.getattr("xmlns") == "w:g2" && n.getattr("type") == "get"))
                            {
                                var id = query.getattr("id")!;
                                if (!answered.Add(id)) continue;
                                var participants = Roster(Interlocked.Increment(ref groupQueries));
                                var group = new BinaryNode("group")
                                {
                                    attrs = { ["id"] = Group.Split('@')[0], ["creation"] = "1700000000", ["s_t"] = "1700000000", ["subject"] = "G", ["addressing_mode"] = "lid" },
                                    content = participants.Select(p => ParticipantNode(p)).ToArray(),
                                };
                                Send(new BinaryNode("iq", group) { attrs = { ["id"] = id, ["type"] = "result", ["from"] = query.getattr("to") ?? Group } });
                            }
                        }
                        catch (Exception) when (stop.IsCancellationRequested) { }
                        catch (Exception) { /* the next round retries */ }

                        await Task.Delay(5);
                    }
                });
            }

            private static BinaryNode ParticipantNode(GroupParticipantModel p)
            {
                var node = new BinaryNode("participant") { attrs = { ["jid"] = p.ID } };
                if (p.ParticipantType != null) node.attrs["type"] = p.ParticipantType;
                if (p.PhoneNumber != null) node.attrs["phone_number"] = p.PhoneNumber;
                return node;
            }

            public BinaryNode Stanza(Func<BinaryNode, bool>? match = null, string what = "a message stanza")
                => Server.WaitFor(n => n.tag == "message" && (match == null || match(n)), what);

            public BinaryNode StanzaById(string id) => Stanza(n => n.getattr("id") == id, "the stanza of " + id);

            public int MessageStanzas => Server.Count(n => n.tag == "message");

            /// <summary>Polls a condition, flushing the buffered events (the socket buffers until the offline notifications are done) on every round.</summary>
            public bool Until(Func<bool> condition, TimeSpan? timeout = null)
                => SpinWait.SpinUntil(() =>
                {
                    Socket.EV.Flush();
                    Thread.Sleep(10);
                    return condition();
                }, timeout ?? Wait);

            public void Ack(string jid, string id, string? error = null)
            {
                var ack = new BinaryNode("ack") { attrs = new() { ["class"] = "message", ["from"] = jid, ["id"] = id } };
                if (error != null) ack.attrs["error"] = error;
                Send(ack);
            }

            public void Dispose()
            {
                stop.Cancel();
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        // ------------------------------------------------------------------ helpers

        private static BinaryNode[] Children(BinaryNode node) => node.content as BinaryNode[] ?? [];
        private static BinaryNode? Child(BinaryNode node, string tag) => Children(node).FirstOrDefault(c => c.tag == tag);
        private static IEnumerable<BinaryNode> ChildrenOf(BinaryNode node, string tag) => Children(node).Where(c => c.tag == tag);

        private static List<WebMessageInfo> History(long now)
        {
            var first = M8PartF4Tests.Text("OLD1", now - 600, m => { m.Key.Participant = OldMember; m.UserReceipt.Add(new UserReceipt { UserJid = OldMember, ReadTimestamp = now }); });
            var second = M8PartF4Tests.Text("OLD2", now - 300, m => { m.Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "OLD2" }; m.Status = WebMessageInfo.Types.Status.ServerAck; });
            return [first, second];
        }

        /// <summary>What the peer decrypts of a node of the bundle stanza: its <c>to</c> child's <c>enc</c>.</summary>
        private static async Task<Message> PeerReadsAsync(Rig rig, BinaryNode stanza, string peerJid)
        {
            var to = ChildrenOf(Child(stanza, "participants")!, "to").Single(t => t.getattr("jid") == peerJid);
            var enc = Child(to, "enc")!;
            var cipher = new SessionCipher(rig.Peers[peerJid].Storage, new ProtocolAddress(MeLid));
            var bytes = (byte[])enc.content;
            var plain = enc.getattr("type") == "pkmsg" ? await cipher.DecryptPreKeyWhisperMessageAsync(bytes) : await cipher.DecryptWhisperMessageAsync(bytes);
            return Message.Parser.ParseFrom(plain.UnpadRandomMax16());
        }

        /// <summary>Decrypts an uploaded bundle with its media key, as a receiver does.</summary>
        private static GroupHistory DecryptBundle(byte[] enc, ByteString mediaKey)
        {
            var keys = MediaMessageUtil.GetMediaKeys(mediaKey.ToByteArray(), "group-history");
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            var plain = aes.CreateDecryptor(keys.CipherKey, keys.IV).TransformFinalBlock(enc, 0, enc.Length - 10);
            var mac = HMACSHA256.HashData(keys.MacKey, keys.IV.Concat(enc.Take(enc.Length - 10)).ToArray()).AsSpan(0, 10).ToArray();
            Assert.That(enc.TakeLast(10), Is.EqualTo(mac), "the MAC of the upload");
            return GroupHistoryUtil.DecodeGroupHistory(GroupHistoryUtil.DecompressGroupHistory(plain));
        }

        private static async Task<SendGroupHistoryResult> SendAndAckAsync(Rig rig, IReadOnlyList<string> receivers, IEnumerable<WebMessageInfo> messages, SendGroupHistoryOptions? options = null, bool ackNotice = false)
        {
            var sending = rig.Socket.SendGroupHistory(Group, receivers, messages, options);
            var bundleStanza = rig.Stanza(what: "the bundle stanza");
            rig.Ack(Group, bundleStanza.getattr("id")!);
            var result = await sending.WaitAsync(Wait);
            if (ackNotice && result.Notice != null) rig.Ack(Group, result.Notice.Key.Id);
            return result;
        }

        // ================================================================== 1. the bundle and the notice

        [Test]
        public async Task SendGroupHistory_SendsTheBundleOnlyToTheReceiversAndMyOtherDevices_ThenTheNoticeToTheGroup()
        {
            using var rig = await Rig.ConnectedAsync();
            var now = RealNow;
            var sending = rig.Socket.SendGroupHistory(Group, [NewMemberPn], History(now));
            var bundleStanza = rig.Stanza(what: "the bundle stanza");

            // the notice waits for the bundle's ack
            await Task.Delay(100);
            Assert.That(rig.MessageStanzas, Is.EqualTo(1));
            rig.Ack(Group, bundleStanza.getattr("id")!);
            var result = await sending.WaitAsync(Wait);

            // the upload goes to the group-history media
            Assert.That(rig.Socket.UploadOptions.Single().MediaType, Is.EqualTo("group-history"));
            Assert.That(rig.Socket.UploadOptions.Single().FileEncSha256B64, Is.EqualTo(Convert.ToBase64String(result.Bundle.Message.MessageHistoryBundle.FileEncSha256.ToByteArray())));

            // the bundle stanza: group direct fanout
            Assert.That(bundleStanza.getattr("to"), Is.EqualTo(Group));
            Assert.That(bundleStanza.getattr("type"), Is.EqualTo("media"));
            Assert.That(bundleStanza.getattr("addressing_mode"), Is.EqualTo("lid"));
            Assert.That(bundleStanza.getattr("id"), Is.EqualTo(result.Bundle.Key.Id));
            var tos = ChildrenOf(Child(bundleStanza, "participants")!, "to").ToList();
            Assert.That(tos.Select(t => t.getattr("jid")).Order(), Is.EqualTo(new[] { "9000000001:1@lid", "9000000001@lid", NewMember }.Order()));
            foreach (var to in tos)
            {
                var enc = Child(to, "enc")!;
                Assert.That(enc.getattr("v"), Is.EqualTo("2"));
                Assert.That(enc.getattr("type"), Is.EqualTo("pkmsg"));
                Assert.That(enc.getattr("mediatype"), Is.EqualTo("group_history"));
            }

            var skmsg = ChildrenOf(bundleStanza, "enc").Single();
            Assert.That((skmsg.getattr("v"), skmsg.getattr("type"), skmsg.getattr("mediatype")), Is.EqualTo(("2", "skmsg", "group_history")));
            Assert.That(skmsg.content is not byte[] { Length: > 0 }, Is.True, "the skmsg enc of a group direct send is empty");
            Assert.That(Child(bundleStanza, "device-identity"), Is.Not.Null, "pre key messages carry the device identity");

            // one <message> per bundled message in the <reporting> node
            var reporting = ChildrenOf(bundleStanza, "reporting").Single();
            var reported = ChildrenOf(reporting, "message").ToList();
            Assert.That(reported.Select(m => m.getattr("id")), Is.EqualTo(new[] { "OLD2", "OLD1" }));
            Assert.That(Child(reported[0], "reporting_token")!.getattr("v"), Is.EqualTo("2"));
            Assert.That(Child(bundleStanza, "reporting") != null && ChildrenOf(bundleStanza, "reporting").Count() == 1, Is.True, "no per-message token of the bundle itself");

            // the receiver gets the bundle, my other device gets it wrapped in deviceSentMessage
            var toReceiver = await PeerReadsAsync(rig, bundleStanza, NewMember);
            var bundle = toReceiver.MessageHistoryBundle;
            Assert.That(bundle.Mimetype, Is.EqualTo("application/protobuf"));
            Assert.That(bundle.DirectPath, Is.EqualTo("/group-history-path"));
            Assert.That(bundle.MessageHistoryMetadata.HistoryReceivers, Is.EqualTo(new[] { NewMember }));
            Assert.That(bundle.MessageHistoryMetadata.MessageCount, Is.EqualTo(2));
            Assert.That(bundle.MessageHistoryMetadata.OldestMessageTimestampInWindow, Is.EqualTo(now - 600));
            Assert.That(bundle.MediaKey.Length, Is.EqualTo(32));
            Assert.That(toReceiver.MessageContextInfo.MessageSecret.Length, Is.EqualTo(32));
            Assert.That(toReceiver.DeviceSentMessage, Is.Null);

            var toMyDevice = await PeerReadsAsync(rig, bundleStanza, "9000000001@lid");
            Assert.That(toMyDevice.DeviceSentMessage.DestinationJid, Is.EqualTo(Group));
            Assert.That(toMyDevice.DeviceSentMessage.Message.MessageHistoryBundle, Is.Not.Null);

            // the notice: a normal sender key send to the group, hidden on decrypt failure
            var notice = rig.Stanza(n => n.getattr("id") == result.Notice!.Key.Id, "the notice stanza");
            Assert.That(notice.getattr("to"), Is.EqualTo(Group));
            Assert.That(notice.getattr("type"), Is.EqualTo("text"));
            var noticeEnc = ChildrenOf(notice, "enc").Single(e => e.getattr("type") == "skmsg");
            Assert.That(noticeEnc.getattr("decrypt-fail"), Is.EqualTo("hide"));
            Assert.That(((byte[])noticeEnc.content).Length, Is.GreaterThan(0));
            Assert.That(result.Notice.Message.MessageHistoryNotice.MessageHistoryMetadata.HistoryReceivers, Is.EqualTo(new[] { NewMember }));
            Assert.That(result.Notice.Message.MessageHistoryNotice.MessageHistoryMetadata.MessageCount, Is.EqualTo(2));

            Assert.That(result.SharedMessageKeys.Select(k => k.Id), Is.EqualTo(new[] { "OLD2", "OLD1" }));
            Assert.That(result.Bundle.Status, Is.EqualTo(WebMessageInfo.Types.Status.ServerAck));
            Assert.That(result.NoticeError, Is.Null);
        }

        [Test]
        public async Task SendGroupHistory_UploadsTheBundleThatTheMediaKeyDecrypts()
        {
            using var rig = await Rig.ConnectedAsync();
            var now = RealNow;
            var result = await SendAndAckAsync(rig, [NewMember], History(now), new SendGroupHistoryOptions { SendNotice = false });

            var bundled = DecryptBundle(rig.Socket.Uploads.Single(), result.Bundle.Message.MessageHistoryBundle.MediaKey);
            Assert.That(bundled.Messages.Select(m => m.Key.Id), Is.EqualTo(new[] { "OLD2", "OLD1" }));
            Assert.That(bundled.Messages[1].Participant, Is.EqualTo(OldMember));
            Assert.That(bundled.Messages[1].UserReceipt, Is.Empty, "receipts are not shared");
            Assert.That(Convert.ToHexString(SHA256.HashData(rig.Socket.Uploads.Single())), Is.EqualTo(Convert.ToHexString(result.Bundle.Message.MessageHistoryBundle.FileEncSha256.ToByteArray())));
        }

        [Test]
        public async Task SendGroupHistory_WithoutTheNotice_DoesNotWaitForTheAck_AndTheBundleStaysPending()
        {
            using var rig = await Rig.ConnectedAsync();
            var result = await rig.Socket.SendGroupHistory(Group, [NewMember], History(RealNow), new SendGroupHistoryOptions { SendNotice = false }).WaitAsync(Wait);

            Assert.That(result.Notice, Is.Null);
            Assert.That(result.Bundle.Status, Is.EqualTo(WebMessageInfo.Types.Status.Pending));
            Assert.That(rig.MessageStanzas, Is.EqualTo(1));
        }

        [Test]
        public async Task SendGroupHistory_AddsAnOutOfWindowPin_Comments_AndTheTheme()
        {
            using var rig = await Rig.ConnectedAsync();
            var now = RealNow;
            var pinned = M8PartF4Tests.Text("PINNED", now - 60 * M8PartF4Tests.Day, m => { m.Key.Participant = OldMember; m.Message = new Message { Conversation = "rules" }; });
            var comment = M8PartF4Tests.Text("COMMENT", now - 200, m => { m.Key.Participant = OldMember; m.CommentMetadata = new CommentMetadata { CommentParentKey = new MessageKey { Id = "OLD1" } }; });
            var orphan = M8PartF4Tests.Text("ORPHAN", now - 200, m => { m.Key.Participant = OldMember; m.CommentMetadata = new CommentMetadata { CommentParentKey = new MessageKey { Id = "NOT_SHARED" } }; });
            var theme = new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "THEME" }, MessageTimestamp = (ulong)(now - 900) };

            var result = await SendAndAckAsync(rig, [NewMember], History(now), new SendGroupHistoryOptions { SendNotice = false, PinnedMessages = [pinned], CommentMessages = [comment, orphan], ThemeMessage = theme });
            var bundled = DecryptBundle(rig.Socket.Uploads.Single(), result.Bundle.Message.MessageHistoryBundle.MediaKey);

            Assert.That(bundled.Messages.Select(m => m.Key.Id), Is.EqualTo(new[] { "OLD2", "OLD1" }));
            Assert.That(bundled.OutOfWindowPinnedMessages!.Select(m => m.Key.Id), Is.EqualTo(new[] { "PINNED" }));
            Assert.That(bundled.CommentMessages!.Select(m => m.Key.Id), Is.EqualTo(new[] { "COMMENT" }));
            Assert.That(bundled.ThemeMessage!.Key.Id, Is.EqualTo("THEME"));
            Assert.That(result.Bundle.Message.MessageHistoryBundle.MessageHistoryMetadata.MessageCount, Is.EqualTo(2));
            // WAWebGroupHistoryReportingTokenGenerator covers messages, lists, comments and pins, not the theme
            var reporting = ChildrenOf(rig.StanzaById(result.Bundle.Key.Id), "reporting").Single();
            Assert.That(ChildrenOf(reporting, "message").Select(m => m.getattr("id")), Is.EqualTo(new[] { "OLD2", "OLD1", "COMMENT", "PINNED" }));
        }

        [Test]
        public async Task SendGroupHistory_KeepsACommentOnAnOutOfWindowPin_AndCapsTheTimeWindowAt30Days()
        {
            using var rig = await Rig.ConnectedAsync();
            var now = RealNow;
            var pinned = M8PartF4Tests.Text("PINNED", now - 60 * M8PartF4Tests.Day, m => m.Key.Participant = OldMember);
            var onPin = M8PartF4Tests.Text("ON_PIN", now - 200, m => { m.Key.Participant = OldMember; m.CommentMetadata = new CommentMetadata { CommentParentKey = new MessageKey { Id = "PINNED", FromMe = false, Participant = OldMember } }; });
            var tooOld = M8PartF4Tests.Text("OLD31", now - 31 * M8PartF4Tests.Day);

            var result = await SendAndAckAsync(rig, [NewMember], [.. History(now), tooOld], new SendGroupHistoryOptions
            {
                SendNotice = false,
                TimeLimitSeconds = 60 * M8PartF4Tests.Day,
                PinnedMessages = [pinned],
                CommentMessages = [onPin],
            });

            Assert.That(result.SharedMessageKeys.Select(k => k.Id), Is.EqualTo(new[] { "OLD2", "OLD1" }));
            var bundled = DecryptBundle(rig.Socket.Uploads.Single(), result.Bundle.Message.MessageHistoryBundle.MediaKey);
            Assert.That(bundled.OutOfWindowPinnedMessages!.Select(m => m.Key.Id), Is.EqualTo(new[] { "PINNED" }));
            Assert.That(bundled.CommentMessages!.Select(m => m.Key.Id), Is.EqualTo(new[] { "ON_PIN" }));
        }

        [Test]
        public async Task SendGroupHistory_ASmallerWindowSharesLess()
        {
            using var rig = await Rig.ConnectedAsync();
            var now = RealNow;
            var result = await SendAndAckAsync(rig, [NewMember], History(now), new SendGroupHistoryOptions { SendNotice = false, TimeLimitSeconds = 400, Limit = 5 });
            Assert.That(result.SharedMessageKeys.Select(k => k.Id), Is.EqualTo(new[] { "OLD2" }));
        }

        [Test]
        public async Task SendGroupHistory_SharesThePollAddOptionsOfASharedPoll()
        {
            using var rig = await Rig.ConnectedAsync();
            var now = RealNow;
            var poll = M8PartF4Tests.Text("POLL", now - 100, m =>
            {
                m.Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "POLL" };
                m.Message = new Message { PollCreationMessage = new Message.Types.PollCreationMessage { Name = "q", Options = { new Message.Types.PollCreationMessage.Types.Option { OptionName = "a" } } } };
            });
            var option = M8PartF4Tests.Text("OPT", now - 50, m =>
            {
                m.Key.Participant = OldMember;
                m.Message = new Message
                {
                    PollAddOptionMessage = new Message.Types.PollAddOptionMessage { AddOption = new Message.Types.PollCreationMessage.Types.Option { OptionName = "b", OptionHash = "h" } },
                    MessageContextInfo = new MessageContextInfo { MessageAssociation = new MessageAssociation { AssociationType = MessageAssociation.Types.AssociationType.PollAddOption, ParentMessageKey = new MessageKey { Id = "POLL" } } },
                };
            });
            var result = await SendAndAckAsync(rig, [NewMember], [poll], new SendGroupHistoryOptions { SendNotice = false, PollAddOptionMessages = [option] });
            var bundled = DecryptBundle(rig.Socket.Uploads.Single(), result.Bundle.Message.MessageHistoryBundle.MediaKey);

            var list = bundled.UncountedAssociatedMessageLists!.Single();
            Assert.That(list.AssociationType, Is.EqualTo((int)MessageAssociation.Types.AssociationType.PollAddOption));
            Assert.That(list.ParentMessage, Is.EqualTo(new MessageKey { RemoteJid = Group, FromMe = true, Id = "POLL" }));
            Assert.That(list.Messages.Single().Message.PollAddOptionMessage.AddOption.OptionName, Is.EqualTo("b"));
            Assert.That(result.SharedMessageKeys.Select(k => k.Id), Is.EqualTo(new[] { "POLL" }), "the option is not a counted message");
            var reporting = ChildrenOf(rig.StanzaById(result.Bundle.Key.Id), "reporting").Single();
            Assert.That(ChildrenOf(reporting, "message").Select(m => m.getattr("id")), Is.EqualTo(new[] { "POLL", "OPT" }));
        }

        [Test]
        public async Task SendGroupHistory_AppliesThePatchBeforeSendingToTheReceiversDevices()
        {
            var seen = new List<string>();
            using var rig = await Rig.ConnectedAsync(config => config.PatchMessageBeforeSending = (message, jids) =>
            {
                lock (seen) seen.AddRange(jids);
                if (message.MessageHistoryBundle == null) return message;
                var patched = message.Clone();
                patched.MessageHistoryBundle.ContextInfo = new ContextInfo { StanzaId = "patched" };
                return patched;
            });
            var result = await SendAndAckAsync(rig, [NewMember], History(RealNow), new SendGroupHistoryOptions { SendNotice = false });

            Assert.That(seen, Does.Contain(NewMember));
            var toReceiver = await PeerReadsAsync(rig, rig.StanzaById(result.Bundle.Key.Id), NewMember);
            Assert.That(toReceiver.MessageHistoryBundle.ContextInfo.StanzaId, Is.EqualTo("patched"));
            Assert.That(toReceiver.MessageHistoryBundle.DirectPath, Is.EqualTo("/group-history-path"));
        }

        [Test]
        public async Task SendGroupHistory_EmitsTheBundleAndTheNoticeAsOwnMessages()
        {
            using var rig = await Rig.ConnectedAsync();
            var upserts = new List<MessageEventModel>();
            using var tap = rig.Socket.EV.OnSync(BaileysEvents.MessagesUpsert, upserts.Add);
            var result = await SendAndAckAsync(rig, [NewMember], History(RealNow));

            Assert.That(rig.Until(() => upserts.Sum(u => u.Messages.Length) == 2), Is.True);
            Assert.That(upserts.SelectMany(u => u.Messages).Select(m => m.Key.Id), Is.EquivalentTo(new[] { result.Bundle.Key.Id, result.Notice!.Key.Id }));
        }

        // ================================================================== 2. receivers and the roster

        [Test]
        public async Task SendGroupHistory_FailsWhenAReceiverLeftTheGroupBeforeTheBundleWasSent()
        {
            using var rig = await Rig.ConnectedAsync();
            // the first read of the roster resolves the receivers, the second (of the relay) no longer has the new member
            rig.Roster = call => call == 1 ? Rig.FullRoster() : Rig.FullRoster().Where(p => p.ID != NewMember).ToList();

            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory(Group, [NewMember, OldMember], History(RealNow), new SendGroupHistoryOptions { SendNotice = false }))!;
            Assert.That(ex.Message, Does.Contain("no longer participants"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(409));
            Assert.That(rig.MessageStanzas, Is.EqualTo(0));
        }

        [Test]
        public async Task SendGroupHistory_ChecksTheReceiversAgainstTheLiveRoster_EvenWhenTheGroupMetadataIsCached()
        {
            using var rig = await Rig.ConnectedAsync();
            rig.Cache = () => new GroupMetadataModel { ID = Group, AddressingMode = "lid", Participants = Rig.FullRoster().ToArray() };
            rig.Roster = _ => Rig.FullRoster().Where(p => p.ID != NewMember).ToList();

            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory(Group, [NewMember], History(RealNow), new SendGroupHistoryOptions { SendNotice = false }))!;
            Assert.That(ex.Message, Does.Contain("no longer participants"));
            Assert.That(rig.MessageStanzas, Is.EqualTo(0));
        }

        [Test]
        public async Task SendGroupHistory_ReadsTheLiveRoster_WhenTheCacheDoesNotKnowAReceiverYet()
        {
            using var rig = await Rig.ConnectedAsync();
            rig.Cache = () => new GroupMetadataModel { ID = Group, AddressingMode = "lid", Participants = Rig.FullRoster().Where(p => p.ID != NewMember).ToArray() };

            var result = await SendAndAckAsync(rig, [NewMember], History(RealNow), new SendGroupHistoryOptions { SendNotice = false });
            Assert.That(result.Bundle.Message.MessageHistoryBundle.MessageHistoryMetadata.HistoryReceivers, Is.EqualTo(new[] { NewMember }));
            Assert.That(rig.GroupQueries, Is.GreaterThanOrEqualTo(1));
        }

        [Test]
        public async Task SendGroupHistory_UsesTheCachedRosterForTheLookup_WhenItKnowsEveryReceiver()
        {
            using var rig = await Rig.ConnectedAsync();
            rig.Cache = () => new GroupMetadataModel { ID = Group, AddressingMode = "lid", Participants = Rig.FullRoster().ToArray() };
            var result = await SendAndAckAsync(rig, [NewMemberPn], History(RealNow), new SendGroupHistoryOptions { SendNotice = false });

            Assert.That(result.Bundle.Message.MessageHistoryBundle.MessageHistoryMetadata.HistoryReceivers, Is.EqualTo(new[] { NewMember }), "a PN receiver is named by its LID in a LID group");
            Assert.That(rig.GroupQueries, Is.EqualTo(1), "only the relay reads the live roster");
        }

        [Test]
        public async Task SendGroupHistory_RejectsReceiversThatAreNotInTheGroup_OrNoneAtAll()
        {
            using var rig = await Rig.ConnectedAsync();
            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory(Group, ["77777@lid"], History(RealNow), new SendGroupHistoryOptions { SendNotice = false }))!;
            Assert.That(ex.Message, Does.Contain("none of the receivers is a participant"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(400));
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory(Group, [], History(RealNow)))!.Message, Is.EqualTo("no history receivers given"));
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory("1@s.whatsapp.net", [NewMember], History(RealNow)))!.Message, Is.EqualTo("group history can only be sent to a group"));
        }

        [Test]
        public async Task SendGroupHistory_FailsWhenAReceiverHasNoDeviceToDeliverTo()
        {
            using var rig = await Rig.ConnectedAsync();
            await rig.Cache_("92222", "lid");

            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory(Group, [NewMember], History(RealNow), new SendGroupHistoryOptions { SendNotice = false }))!;
            Assert.That(ex.Message, Does.Contain("every receiver"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(500));
            Assert.That(rig.MessageStanzas, Is.EqualTo(0));
        }

        // ================================================================== 3. what is left out, what is refused

        [Test]
        public async Task SendGroupHistory_LeavesOutCommentsWhoseDisappearingTimerHasRunOut()
        {
            using var rig = await Rig.ConnectedAsync();
            var now = RealNow;
            WebMessageInfo Comment(string id, Action<WebMessageInfo>? extra = null) => M8PartF4Tests.Text(id, now - 2 * M8PartF4Tests.Day, m =>
            {
                m.Key.Participant = OldMember;
                m.CommentMetadata = new CommentMetadata { CommentParentKey = new MessageKey { Id = "OLD1" } };
                extra?.Invoke(m);
            });
            var result = await SendAndAckAsync(rig, [NewMember], History(now), new SendGroupHistoryOptions { SendNotice = false, CommentMessages = [Comment("EXPIRED", m => m.EphemeralDuration = (uint)M8PartF4Tests.Day), Comment("KEPT")] });

            Assert.That(DecryptBundle(rig.Socket.Uploads.Single(), result.Bundle.Message.MessageHistoryBundle.MediaKey).CommentMessages!.Select(m => m.Key.Id), Is.EqualTo(new[] { "KEPT" }));
        }

        [Test]
        public async Task SendGroupHistory_LeavesOutACommentWhoseParentNamesAnotherAuthor()
        {
            using var rig = await Rig.ConnectedAsync();
            var now = RealNow;
            WebMessageInfo Comment(string id, string? parentParticipant = null) => M8PartF4Tests.Text(id, now - 200, m =>
            {
                m.Key.Participant = OldMember;
                var parent = new MessageKey { Id = "OLD1" };
                if (parentParticipant != null) { parent.FromMe = false; parent.Participant = parentParticipant; }
                m.CommentMetadata = new CommentMetadata { CommentParentKey = parent };
            });
            var result = await SendAndAckAsync(rig, [NewMember], History(now), new SendGroupHistoryOptions { SendNotice = false, CommentMessages = [Comment("ID_ONLY"), Comment("RIGHT", OldMember), Comment("WRONG", "99999@lid")] });

            Assert.That(DecryptBundle(rig.Socket.Uploads.Single(), result.Bundle.Message.MessageHistoryBundle.MediaKey).CommentMessages!.Select(m => m.Key.Id), Is.EqualTo(new[] { "ID_ONLY", "RIGHT" }));
        }

        [Test]
        public async Task SendGroupHistory_LeavesOutAThemeMessageFromAnotherChat()
        {
            using var rig = await Rig.ConnectedAsync();
            var theme = new WebMessageInfo { Key = new MessageKey { RemoteJid = "999@g.us", FromMe = true, Id = "THEME" }, MessageTimestamp = (ulong)(RealNow - 900) };
            var result = await SendAndAckAsync(rig, [NewMember], History(RealNow), new SendGroupHistoryOptions { SendNotice = false, ThemeMessage = theme });

            Assert.That(DecryptBundle(rig.Socket.Uploads.Single(), result.Bundle.Message.MessageHistoryBundle.MediaKey).ThemeMessage, Is.Null);
        }

        [Test]
        public async Task SendGroupHistory_RefusesABundleWithMoreRecordsThanReceiversDecode_BeforeUploading()
        {
            using var rig = await Rig.ConnectedAsync();
            var now = RealNow;
            var comments = Enumerable.Range(0, GroupHistoryUtil.GroupHistoryMaxRecords).Select(i => new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = $"C{i}", Participant = OldMember },
                MessageTimestamp = (ulong)(now - 200),
                CommentMetadata = new CommentMetadata { CommentParentKey = new MessageKey { Id = "OLD1" } },
            }).ToList();

            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory(Group, [NewMember], History(now), new SendGroupHistoryOptions { SendNotice = false, CommentMessages = comments }))!;
            Assert.That(ex.Message, Does.Contain("too many records"));
            Assert.That(rig.Socket.Uploads, Is.Empty);
        }

        [Test]
        public async Task SendGroupHistory_RefusesAnUploadThatReturnsNoDirectPath()
        {
            using var rig = await Rig.ConnectedAsync();
            rig.Socket.DirectPath = null;
            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory(Group, [NewMember], History(RealNow), new SendGroupHistoryOptions { SendNotice = false }))!;
            Assert.That(ex.Message, Does.Contain("no direct path"));
            Assert.That(ex.Data.StatusCode, Is.EqualTo(502));
            Assert.That(rig.MessageStanzas, Is.EqualTo(0));
        }

        [TestCase(double.NaN)]
        [TestCase(0.0)]
        [TestCase(-5.0)]
        [TestCase(double.PositiveInfinity)]
        public async Task SendGroupHistory_RejectsATimeLimitThatIsNotAPositiveNumber(double limit)
        {
            using var rig = await Rig.ConnectedAsync();
            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory(Group, [NewMember], History(RealNow), new SendGroupHistoryOptions { TimeLimitSeconds = limit }))!;
            Assert.That(ex.Message, Does.Contain("timeLimitSeconds"));
            Assert.That(rig.Socket.Uploads, Is.Empty);
        }

        [Test]
        public async Task SendGroupHistory_RejectsWhenNothingCanBeShared()
        {
            using var rig = await Rig.ConnectedAsync();
            var old = M8PartF4Tests.Text("OLD", RealNow - 40 * M8PartF4Tests.Day);
            var ex = Assert.ThrowsAsync<Boom>(() => rig.Socket.SendGroupHistory(Group, [NewMember], [old]))!;
            Assert.That(ex.Message, Does.Contain("none of the messages"));
            Assert.That(rig.Socket.Uploads, Is.Empty);
        }

        [Test]
        public async Task SendGroupHistory_DoesNotSendTheNotice_WhenTheServerRejectsTheBundle()
        {
            using var rig = await Rig.ConnectedAsync();
            var sending = rig.Socket.SendGroupHistory(Group, [NewMember], History(RealNow));
            var bundleStanza = rig.Stanza(what: "the bundle stanza");
            rig.Ack(Group, bundleStanza.getattr("id")!, "479");

            var ex = Assert.ThrowsAsync<Boom>(() => sending.WaitAsync(Wait))!;
            Assert.That(ex.Message, Does.Contain("rejected"));
            await Task.Delay(100);
            Assert.That(rig.MessageStanzas, Is.EqualTo(1));
        }

        [Test]
        public async Task SendGroupHistory_ReturnsTheDeliveredBundleWithNoticeError_WhenTheNoticeFails()
        {
            using var rig = await Rig.ConnectedAsync();
            var sending = rig.Socket.SendGroupHistory(Group, [NewMember], History(RealNow));
            var bundleStanza = rig.Stanza(what: "the bundle stanza");
            // the notice is a normal group send: it reads the group metadata, which now fails
            rig.Cache = () => throw new InvalidOperationException("roster unavailable");
            rig.Ack(Group, bundleStanza.getattr("id")!);
            var result = await sending.WaitAsync(Wait);

            Assert.That(result.Bundle.Key.Id, Is.EqualTo(bundleStanza.getattr("id")));
            Assert.That(result.SharedMessageKeys.Select(k => k.Id), Is.EqualTo(new[] { "OLD2", "OLD1" }));
            Assert.That(result.Notice, Is.Null);
            Assert.That(result.NoticeError!.Message, Is.EqualTo("roster unavailable"));
        }

        // ================================================================== 4. a retry of the bundle

        private static BinaryNode RetryReceipt(string from, string participant, string id, Party device)
        {
            var bundle = device.Bundle();
            static byte[] Id(uint value) => [(byte)(value >> 16), (byte)(value >> 8), (byte)value];
            var keys = new BinaryNode("keys",
                new BinaryNode("type", Constants.KEY_BUNDLE_TYPE),
                new BinaryNode("identity", bundle.IdentityKey[1..]),
                new BinaryNode("skey", new BinaryNode("id", Id(bundle.SignedPreKey.KeyId)), new BinaryNode("value", bundle.SignedPreKey.Public[1..]), new BinaryNode("signature", bundle.SignedPreKey.Signature)),
                new BinaryNode("key", new BinaryNode("id", Id(bundle.PreKey.KeyId)), new BinaryNode("value", bundle.PreKey.Public[1..])));
            var regId = bundle.RegistrationId;
            return new BinaryNode("receipt",
                new BinaryNode("retry") { attrs = { ["count"] = "1" } },
                new BinaryNode("registration", new[] { (byte)(regId >> 24), (byte)(regId >> 16), (byte)(regId >> 8), (byte)regId }),
                keys)
            { attrs = { ["from"] = from, ["participant"] = participant, ["id"] = id, ["type"] = "retry", ["t"] = RealNow.ToString() } };
        }

        [Test]
        public async Task Retry_OfTheBundle_IsResentOnlyPairwiseToAReceiver_NeverToTheGroup()
        {
            // the recent message cache forgets a message after the first answered retry, as upstream, so the app serves it through getMessage
            var stored = new Dictionary<string, Message>();
            using var rig = await Rig.ConnectedAsync(config => config.GetMessage = (key, _) => Task.FromResult(stored.GetValueOrDefault(key.Id)));
            var result = await SendAndAckAsync(rig, [NewMember], History(RealNow), new SendGroupHistoryOptions { SendNotice = false });
            var id = result.Bundle.Key.Id;
            stored[id] = result.Bundle.Message;
            var before = rig.MessageStanzas;

            // a member that is not a receiver is refused: no session work, no stanza
            rig.Send(RetryReceipt(Group, OldMember, id, Party.Create()));
            Assert.That(SpinWait.SpinUntil(() => rig.Server.Count(n => n.tag == "ack") > 0 || rig.Server.Count(n => n.tag == "receipt") > 0, Wait), Is.True, "the retry receipt is acknowledged");
            await Task.Delay(300);
            Assert.That(rig.MessageStanzas, Is.EqualTo(before), "nothing was resent to a non-receiver");

            // a receiver gets the bundle again, alone, without the group's sender key
            var receiverDevice = Party.Create();
            rig.Send(RetryReceipt(Group, NewMember, id, receiverDevice));
            var resend = rig.Stanza(n => n.getattr("id") == id && n.getattr("participant") == NewMember, "the resend to the receiver");

            Assert.That(resend.getattr("to"), Is.EqualTo(Group));
            Assert.That(resend.getattr("type"), Is.EqualTo("media"));
            var enc = Children(resend).Where(c => c.tag == "enc").ToList();
            Assert.That(enc.Select(e => e.getattr("type")), Has.None.EqualTo("skmsg"));
            Assert.That(enc.Single().getattr("count"), Is.EqualTo("1"));
            Assert.That(enc.Single().getattr("mediatype"), Is.EqualTo("group_history"));
            Assert.That(Child(resend, "participants"), Is.Null);
            Assert.That(Child(resend, "reporting"), Is.Null, "a single device resend carries no tokens");

            var cipher = new SessionCipher(receiverDevice.Storage, new ProtocolAddress(MeLid));
            var plain = await cipher.DecryptPreKeyWhisperMessageAsync((byte[])enc.Single().content);
            Assert.That(Message.Parser.ParseFrom(plain.UnpadRandomMax16()).MessageHistoryBundle.DirectPath, Is.EqualTo("/group-history-path"));
        }

        // ================================================================== 5. importing a received bundle

        private static readonly string SenderLid = "55555@lid";

        private static async Task<(Message.Types.MessageHistoryBundle Bundle, byte[] Body)> TwoMessageBundle(long now, params string[] receivers)
        {
            var history = new GroupHistory
            {
                Messages =
                [
                    new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "H2" }, Message = new Message { Conversation = "from the sender" }, MessageTimestamp = (ulong)(now - 60) },
                    new WebMessageInfo
                    {
                        Key = new MessageKey { RemoteJid = Group, FromMe = false, Id = "H1", Participant = "66666@lid" },
                        Participant = "66666@lid",
                        Message = new Message { Conversation = "from someone else", MessageContextInfo = new MessageContextInfo { MessageSecret = ByteString.CopyFrom(Enumerable.Repeat((byte)9, 32).ToArray()) } },
                        MessageTimestamp = (ulong)(now - 120),
                    },
                ],
            };
            return await M8PartF4Tests.MakeBundleAsync(history, receivers, 2);
        }

        private static WebMessageInfo BundleMessage(Message.Types.MessageHistoryBundle bundle, long timestamp, bool fromMe = false) => new()
        {
            Key = new MessageKey { RemoteJid = Group, FromMe = fromMe, Id = "BUNDLE1", Participant = SenderLid },
            Message = new Message { MessageHistoryBundle = bundle },
            MessageTimestamp = (ulong)timestamp,
        };

        private static HttpClient Serving(M8PartF4Tests.ScriptedHandler handler) => new(handler);

        private static M8PartF4Tests.ScriptedHandler Body(byte[] body) => new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }));

        [Test]
        public async Task Import_DownloadsTheBundle_AndEmitsItsMessagesAsHistory()
        {
            using var rig = await Rig.ConnectedAsync(sessions: false);
            var now = RealNow;
            var (bundle, body) = await TwoMessageBundle(now, "9000000001@lid");
            var handler = Body(body);
            rig.Socket.Http = Serving(handler);
            var sets = new List<MessageHistoryModel>();
            using var tap = rig.Socket.EV.OnSync(BaileysEvents.MessagingHistorySet, sets.Add);

            var imported = await rig.Socket.ImportGroupHistoryBundle(BundleMessage(bundle, now));

            Assert.That(imported.Select(m => m.Key), Is.EqualTo(new[]
            {
                new MessageKey { RemoteJid = Group, FromMe = false, Id = "H2", Participant = SenderLid },
                new MessageKey { RemoteJid = Group, FromMe = false, Id = "H1", Participant = "66666@lid" },
            }));
            Assert.That(imported[0].GroupHistoryIndividualMessageInfo.BundleMessageKey.Id, Is.EqualTo("BUNDLE1"));
            Assert.That(handler.Urls.Single(), Does.Contain("/v/t62.1-24/1_2_n.enc"));
            Assert.That(rig.Until(() => sets.Count == 1), Is.True);
            Assert.That(sets[0].Messages.Select(m => m.Key.Id).Order(), Is.EqualTo(new[] { "H1", "H2" }));
            Assert.That(sets[0].SyncType, Is.Null);
            Assert.That(sets[0].Chats, Is.Empty);

            // imported messages skip ProcessMessage, so their secrets are stored on import
            var parent = await rig.Socket.Secrets.GetAsync(imported[1].Key);
            Assert.That(parent, Is.Not.Null);
            await rig.Socket.Secrets.FlushAsync();
        }

        [Test]
        public async Task Import_RefusesBundlesForOtherReceivers_OwnBundles_AndExpiredBundles()
        {
            using var rig = await Rig.ConnectedAsync(sessions: false);
            var now = RealNow;
            var (other, _) = await TwoMessageBundle(now, "11111@lid");
            var (mine, _) = await TwoMessageBundle(now, "9000000001@lid");

            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.ImportGroupHistoryBundle(BundleMessage(other, now)))!.Message, Does.Contain("not addressed to me"));
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.ImportGroupHistoryBundle(BundleMessage(mine, now, fromMe: true)))!.Message, Does.Contain("received from others"));
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.ImportGroupHistoryBundle(BundleMessage(mine, now - 15 * M8PartF4Tests.Day)))!.Message, Does.Contain("expired"));
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.ImportGroupHistoryBundle(BundleMessage(mine, 0)))!.Message, Does.Contain("expired"));

            var noTimestamp = BundleMessage(mine, now);
            noTimestamp.ClearMessageTimestamp();
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.ImportGroupHistoryBundle(noTimestamp))!.Message, Does.Contain("expired"));

            var notABundle = new WebMessageInfo { Key = new MessageKey { RemoteJid = Group, Id = "X", Participant = SenderLid }, Message = new Message { Conversation = "x" } };
            Assert.That(Assert.ThrowsAsync<Boom>(() => rig.Socket.ImportGroupHistoryBundle(notABundle))!.Message, Does.Contain("not a group history bundle"));
        }

        [Test]
        public async Task Import_AcceptsABundleAddressedToMyPhoneNumber()
        {
            using var rig = await Rig.ConnectedAsync(sessions: false);
            var now = RealNow;
            var (bundle, body) = await TwoMessageBundle(now, "27000000001@s.whatsapp.net");
            rig.Socket.Http = Serving(Body(body));
            Assert.That(await rig.Socket.ImportGroupHistoryBundle(BundleMessage(bundle, now)), Has.Count.EqualTo(2));
        }

        private static BinaryNode BundleStanza(Message.Types.MessageHistoryBundle bundle, long now) => new("message", new BinaryNode("plaintext", new Message { MessageHistoryBundle = bundle }.ToByteArray()))
        {
            attrs = { ["id"] = "BUNDLE1", ["from"] = Group, ["participant"] = SenderLid, ["type"] = "media", ["t"] = now.ToString() },
        };

        [TestCase(true, 1)]
        [TestCase(false, 0)]
        public async Task AutoImport_ImportsAReceivedBundleOnce_OnlyWhenEnabled(bool autoImport, int sets)
        {
            using var rig = await Rig.ConnectedAsync(config => config.AutoImportGroupHistory = autoImport, sessions: false);
            var now = RealNow;
            var (bundle, body) = await TwoMessageBundle(now, "27000000001@s.whatsapp.net");
            var handler = Body(body);
            rig.Socket.Http = Serving(handler);
            var history = new List<MessageHistoryModel>();
            using var tap = rig.Socket.EV.OnSync(BaileysEvents.MessagingHistorySet, history.Add);

            rig.Send(BundleStanza(bundle, now));
            Assert.That(SpinWait.SpinUntil(() => rig.Server.Count(n => n.tag == "ack" || n.tag == "receipt") > 0, Wait), Is.True, "the stanza was handled");
            if (sets > 0) Assert.That(rig.Until(() => history.Count == sets), Is.True, "the bundle was imported");
            // a redelivery does not import again
            rig.Send(BundleStanza(bundle, now));
            await Task.Delay(500);
            rig.Until(() => false, TimeSpan.FromMilliseconds(200));

            Assert.That(history.Count, Is.EqualTo(sets));
            Assert.That(handler.Urls.Count, Is.EqualTo(sets));
        }

        [Test]
        public async Task AutoImport_RetriesAfterAFailedDownload()
        {
            using var rig = await Rig.ConnectedAsync(config => config.AutoImportGroupHistory = true, sessions: false);
            var now = RealNow;
            var (bundle, body) = await TwoMessageBundle(now, "27000000001@s.whatsapp.net");
            var calls = 0;
            var handler = new M8PartF4Tests.ScriptedHandler(_ => Task.FromResult(Interlocked.Increment(ref calls) == 1
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("gone") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }));
            rig.Socket.Http = Serving(handler);
            var history = new List<MessageHistoryModel>();
            using var tap = rig.Socket.EV.OnSync(BaileysEvents.MessagingHistorySet, history.Add);

            rig.Send(BundleStanza(bundle, now));
            Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref calls) >= 1, Wait), Is.True);
            // redeliver until the failed attempt has cleared its marker and a new import starts
            Assert.That(SpinWait.SpinUntil(() =>
            {
                if (Volatile.Read(ref calls) < 2) rig.Send(BundleStanza(bundle, now));
                Thread.Sleep(50);
                return Volatile.Read(ref calls) >= 2;
            }, Wait), Is.True);
            Assert.That(rig.Until(() => history.Count == 1), Is.True);

            rig.Send(BundleStanza(bundle, now));
            await Task.Delay(500);
            rig.Until(() => false, TimeSpan.FromMilliseconds(200));
            Assert.That(history, Has.Count.EqualTo(1));
            Assert.That(Volatile.Read(ref calls), Is.EqualTo(2));
        }

        // ================================================================== 6. a bundle on the receiving end of the wire

        [Test]
        public async Task Receive_ABundleStanzaWithAnEmptySkmsgEnc_IsDecodedFromThePairwiseEnc()
        {
            using var rig = await Rig.ConnectedAsync(sessions: false);
            var now = RealNow;
            var (bundle, _) = await TwoMessageBundle(now, "27000000001@s.whatsapp.net");
            var received = new List<MessageEventModel>();
            using var tap = rig.Socket.EV.OnSync(BaileysEvents.MessagesUpsert, received.Add);

            // what a sender's group direct stanza looks like to a receiver: a plaintext carrier next to the empty skmsg enc
            var stanza = BundleStanza(bundle, now);
            stanza.content = new[] { (BinaryNode)((BinaryNode[])stanza.content)[0], new BinaryNode("enc") { attrs = { ["v"] = "2", ["type"] = "skmsg", ["mediatype"] = "group_history" } } };
            rig.Send(stanza);

            Assert.That(rig.Until(() => received.Count == 1), Is.True);
            var msg = received.Single().Messages.Single();
            Assert.That(msg.Message.MessageHistoryBundle.MessageHistoryMetadata.MessageCount, Is.EqualTo(2));
            Assert.That(msg.MessageStubType, Is.Not.EqualTo(WebMessageInfo.Types.StubType.Ciphertext), "the empty skmsg is skipped, not a decrypt failure");
        }
    }
}
