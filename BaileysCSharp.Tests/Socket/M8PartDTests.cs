using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Auth;
using BaileysCSharp.Tests.Signal;
using Google.Protobuf;
using Proto;
using System.Collections.Concurrent;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M8 part D (receiving), socket level: status stanzas end to end (ack, receipt class, offline queue, retry), status-scoped sessions,
    /// retry receipts, message acks, receipts, server_sync, picture notifications and the notification default case. The tests run the real
    /// socket over a <see cref="FakeTransport"/> with a <see cref="FakeWaServer"/>.
    /// </summary>
    public class M8PartDTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        private const string MePn = "27000000001:3@s.whatsapp.net";
        private const string MeLid = "9000000001:3@lid";
        private const string PeerPn = "27123456789@s.whatsapp.net";
        private const string PeerLid = "150641817182376@lid";
        private const string Group = "120363000000000001@g.us";
        private const string StatusJid = "status@broadcast";

        // ------------------------------------------------------------------ rig

        private sealed class TestSocket : WASocket
        {
            public TestSocket(SocketConfig config) : base(config) { }
            public SignalRepository Signal => Repository;
            public PendingMessageAcks Pending => PendingAcks;
            public Task<string> Canonical(string jid) => CanonicalSessionJidAsync(jid);
        }

        private sealed class StubState : ISocketStateReader
        {
            public ConcurrentDictionary<string, ContactModel> Contacts { get; } = new();
            public ChatModel? GetChat(string? jid) => null;
            public ContactModel? GetContact(string jid) => Contacts.TryGetValue(jid, out var c) ? c : null;
            public MessageModel? GetMessage(string id) => null;
            public GroupMetadataModel? GetGroup(string jid) => null;
        }

        private sealed class Rig : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public FakeWaServer Server { get; }
            public InMemorySignalKeyStore Keys { get; } = new();
            public StubState State { get; } = new();
            public TestSocket Socket { get; }
            public ConcurrentQueue<IReadOnlyList<MessageUpdate>> Updates { get; } = new();
            public ConcurrentQueue<IReadOnlyList<MessageReceiptUpdate>> Receipts { get; } = new();
            public ConcurrentQueue<MessageEventModel> Upserts { get; } = new();
            private readonly SocketConfig config;
            private readonly List<IDisposable> taps = new();

            public Rig(Func<string, bool>? shouldIgnoreJid = null, ILogger? logger = null)
            {
                Server = new FakeWaServer(Transport);
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                creds.Account = new BaileysCSharp.Core.Auth.Account { Details = [1], AccountSignature = [2], AccountSignatureKey = [3], DeviceSignature = [4] };
                config = new SocketConfig
                {
                    SessionName = "m8d-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = Keys },
                    Logger = logger ?? Quiet,
                    TransportFactory = () => Transport,
                    NoiseCertificateRoot = Server.Root,
                    StateReader = State,
                    RetryRequestDelayMs = 0,
                };
                if (shouldIgnoreJid != null) config.ShouldIgnoreJid = shouldIgnoreJid;
                Socket = new TestSocket(config);
                taps.Add(Socket.EV.OnSync(BaileysEvents.MessagesUpdate, u => Updates.Enqueue(u)));
                taps.Add(Socket.EV.OnSync(BaileysEvents.MessageReceiptUpdate, u => Receipts.Enqueue(u)));
                taps.Add(Socket.EV.OnSync(BaileysEvents.MessagesUpsert, m => Upserts.Enqueue(m)));
            }

            public async Task ConnectAsync()
            {
                var connect = Socket.ConnectAsync();
                var handshake = Server.HandshakeAsync();
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
                // the login buffer holds events until the offline sync is done: release it so tests see events right away
                Socket.EV.Flush();
            }

            public async Task Map(string pn, string lid)
            {
                await Keys.SetOneAsync(SignalKeyTypes.LidMapping, pn.Split('@')[0], lid.Split('@')[0]);
                await Keys.SetOneAsync(SignalKeyTypes.LidMapping, lid.Split('@')[0] + "_reverse", pn.Split('@')[0]);
            }

            public BinaryNode Receipt(string id) => Server.WaitFor(n => n.tag == "receipt" && n.getattr("id") == id, "a receipt for " + id);
            public BinaryNode Ack(string id) => Server.WaitFor(n => n.tag == "ack" && n.getattr("id") == id, "an ack for " + id);

            public void Dispose()
            {
                foreach (var tap in taps) tap.Dispose();
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static async Task<Rig> ConnectedRig(Func<string, bool>? shouldIgnoreJid = null, ILogger? logger = null)
        {
            var rig = new Rig(shouldIgnoreJid, logger);
            await rig.ConnectAsync();
            return rig;
        }

        private static string Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

        private static BinaryNode Plain(Message message) => new("plaintext") { content = message.ToByteArray() };

        private static BinaryNode Stanza(string tag, Dictionary<string, string> attrs, params BinaryNode[] children)
            => new(tag) { attrs = attrs, content = children.Length == 0 ? null! : children };

        private static BinaryNode StatusStanza(string id, string from = StatusJid, string participant = PeerPn, string type = "media", params BinaryNode[] children)
            => Stanza("status", new() { ["from"] = from, ["participant"] = participant, ["id"] = id, ["t"] = Now(), ["type"] = type }, children);

        private static BinaryNode BadEnc(string type = "msg") => new("enc") { attrs = new() { ["type"] = type, ["v"] = "2" }, content = new byte[] { 1, 2, 3 } };

        private static BinaryNode[] Children(BinaryNode n) => n.content as BinaryNode[] ?? [];
        private static int GetRetryCount(BinaryNode receipt) => int.Parse(Children(receipt).First(c => c.tag == "retry").getattr("count")!);

        // ================================================================== 1. status stanzas end to end

        [Test]
        public async Task Status_FromStatusBroadcast_IsAnsweredWithAStatusClassReceipt_AndEmitted()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(StatusStanza("S1", children: Plain(new Message { Conversation = "my status" })));

            var receipt = rig.Receipt("S1");
            Assert.That(receipt.getattr("class"), Is.EqualTo("status"));
            Assert.That(receipt.getattr("to"), Is.EqualTo(StatusJid));
            Assert.That(receipt.getattr("participant"), Is.EqualTo(PeerPn));
            // no type = delivered; an inactive client says so
            Assert.That(receipt.getattr("type"), Is.Null.Or.EqualTo("inactive"));
            Assert.That(rig.Server.Count(n => n.tag == "ack"), Is.EqualTo(0), "the receipt answers the stanza, no separate ack");

            Assert.That(SpinWait.SpinUntil(() => !rig.Upserts.IsEmpty, Wait), Is.True);
            var upserted = rig.Upserts.First().Messages.Single();
            Assert.That(upserted.Key.RemoteJid, Is.EqualTo(StatusJid));
            Assert.That(upserted.Message.Conversation, Is.EqualTo("my status"));
        }

        [Test]
        public async Task Status_FromAGroup_IsAnsweredWithAStatusClassReceipt()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(StatusStanza("S2", from: Group, participant: PeerLid, children: Plain(new Message { Conversation = "group status" })));

            var receipt = rig.Receipt("S2");
            Assert.That(receipt.getattr("class"), Is.EqualTo("status"));
            Assert.That(receipt.getattr("to"), Is.EqualTo(Group));
            Assert.That(receipt.getattr("participant"), Is.EqualTo(PeerLid));
        }

        [Test]
        public async Task Status_FromAPlainUser_IsNackedWithParsingError()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("status", new() { ["from"] = PeerPn, ["id"] = "S3", ["t"] = Now(), ["type"] = "media" }));

            var ack = rig.Ack("S3");
            Assert.That(ack.attrs, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["id"] = "S3", ["to"] = PeerPn, ["class"] = "status", ["error"] = "487", ["type"] = "media",
            }));
            Assert.That(rig.Server.Count(n => n.tag == "receipt"), Is.EqualTo(0));
        }

        [Test]
        public async Task Status_OfflineNode_GoesThroughTheOfflineQueue()
        {
            using var rig = await ConnectedRig();
            var stanza = StatusStanza("S4", children: Plain(new Message { Conversation = "offline status" }));
            stanza.attrs["offline"] = "0";
            rig.Server.Send(stanza);

            var receipt = rig.Receipt("S4");
            Assert.That(receipt.getattr("class"), Is.EqualTo("status"));
            Assert.That(SpinWait.SpinUntil(() => !rig.Upserts.IsEmpty, Wait), Is.True);
            Assert.That(rig.Upserts.First().Type, Is.EqualTo(MessageEventType.Append), "an offline stanza is appended, not notified");
        }

        [Test]
        public async Task Status_FromAnIgnoredJid_IsAckedWithoutAnError()
        {
            using var rig = await ConnectedRig(jid => jid == StatusJid);
            rig.Server.Send(StatusStanza("S5", children: Plain(new Message { Conversation = "x" })));

            var ack = rig.Ack("S5");
            Assert.That(ack.getattr("class"), Is.EqualTo("status"));
            Assert.That(ack.getattr("error"), Is.Null, "only messages are nacked for ignored jids");
            Assert.That(ack.getattr("type"), Is.EqualTo("media"));
        }

        [Test]
        public async Task Status_ThatCannotBeDecrypted_SendsAStatusClassRetryReceipt_AndNacksWithAStatusClassAck()
        {
            using var rig = await ConnectedRig();
            await rig.Map(PeerPn, PeerLid); // a known mapping: decrypting a PN sender would otherwise ask usync
            rig.Server.Send(StatusStanza("S6", children: BadEnc()));

            var retry = rig.Receipt("S6");
            Assert.That(retry.getattr("type"), Is.EqualTo("retry"));
            Assert.That(retry.getattr("class"), Is.EqualTo("status"));
            Assert.That(retry.getattr("to"), Is.EqualTo(StatusJid));
            Assert.That(retry.getattr("participant"), Is.EqualTo(PeerPn));

            var ack = rig.Ack("S6");
            Assert.That(ack.getattr("class"), Is.EqualTo("status"));
            Assert.That(ack.getattr("error"), Is.EqualTo(NackReasons.UnhandledError.ToString()));
        }

        [Test]
        public async Task Message_ThatCannotBeDecrypted_RetryReceiptHasNoClass()
        {
            using var rig = await ConnectedRig();
            await rig.Map(PeerPn, PeerLid);
            rig.Server.Send(Stanza("message", new() { ["from"] = PeerPn, ["id"] = "M1", ["t"] = Now(), ["type"] = "text" }, BadEnc()));

            var retry = rig.Receipt("M1");
            Assert.That(retry.getattr("type"), Is.EqualTo("retry"));
            Assert.That(retry.attrs.ContainsKey("class"), Is.False);
        }

        // ================================================================== 2. status session scope

        [Test]
        public void StatusSessionScope_FollowsTheStanzaAndTheMode()
        {
            var meta = new BinaryNode("meta") { attrs = new() { ["session_scope"] = "status" } };
            var broadcastWithScope = Stanza("message", new() { ["from"] = StatusJid }, meta);
            var broadcastNoScope = Stanza("message", new() { ["from"] = StatusJid });
            var groupStatusWithScope = Stanza("status", new() { ["from"] = Group }, meta);
            var groupMessageWithScope = Stanza("message", new() { ["from"] = Group }, meta);
            var groupStatusNoScope = Stanza("status", new() { ["from"] = Group });
            var chat = Stanza("message", new() { ["from"] = PeerPn }, meta);

            Assert.That(MessageDecoder.GetStatusSessionScope(broadcastWithScope), Is.EqualTo(SessionScope.Status), "default mode 1");
            Assert.That(MessageDecoder.GetStatusSessionScope(broadcastNoScope), Is.EqualTo(SessionScope.Default));
            Assert.That(MessageDecoder.GetStatusSessionScope(groupStatusWithScope), Is.EqualTo(SessionScope.Status));
            Assert.That(MessageDecoder.GetStatusSessionScope(groupMessageWithScope), Is.EqualTo(SessionScope.Default), "only a <status> of a group");
            Assert.That(MessageDecoder.GetStatusSessionScope(chat), Is.EqualTo(SessionScope.Default));

            Assert.That(MessageDecoder.GetStatusSessionScope(broadcastWithScope, 0), Is.EqualTo(SessionScope.Default), "mode 0 never");
            Assert.That(MessageDecoder.GetStatusSessionScope(broadcastNoScope, 3), Is.EqualTo(SessionScope.Status), "mode 3 forces status@broadcast");
            Assert.That(MessageDecoder.GetStatusSessionScope(groupStatusNoScope, 3), Is.EqualTo(SessionScope.Default), "a group status needs the scope metadata even forced");
            Assert.That(MessageDecoder.GetStatusSessionScope(groupStatusWithScope, 3), Is.EqualTo(SessionScope.Status));
        }

        [Test]
        public void Decode_StatusKind_FollowsTheStanza()
        {
            var repo = NewRepo().Repo;
            MessageDecryptor Decode(BinaryNode n) => MessageDecoder.DecryptMessageNode(n, MePn, MeLid, repo, Quiet);
            Assert.That(Decode(StatusStanza("1")).StatusKind, Is.EqualTo("personal"));
            Assert.That(Decode(Stanza("message", new() { ["id"] = "2", ["from"] = StatusJid, ["participant"] = PeerPn })).StatusKind, Is.EqualTo("personal"), "status@broadcast is personal even as a message");
            Assert.That(Decode(StatusStanza("3", Group, PeerLid)).StatusKind, Is.EqualTo("group"));
            Assert.That(Decode(StatusStanza("4", "120363@newsletter")).StatusKind, Is.EqualTo("channel"));
            Assert.That(Decode(Stanza("message", new() { ["id"] = "5", ["from"] = Group, ["participant"] = PeerLid })).StatusKind, Is.Null);
            Assert.That(Decode(StatusStanza("6", Group, PeerLid)).IsGroupStatus, Is.True);
            Assert.That(Decode(Stanza("message", new() { ["id"] = "7", ["from"] = Group, ["participant"] = PeerLid },
                new BinaryNode("meta") { attrs = new() { ["is_group_status"] = "true" } })).IsGroupStatus, Is.True);
        }

        private static (SignalRepository Repo, Party Me) NewRepo()
        {
            var me = Party.Create();
            return (new SignalRepository(me.Auth), me);
        }

        private static async Task<bool> Has(SignalRepository repo, string id) => await repo.Keys.GetOneAsync(SignalKeyTypes.Session, id) != null;

        [Test]
        public async Task StatusSession_IsASeparateRow_ValidatedAndDeletedPerScope()
        {
            var (repo, _) = NewRepo();
            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle(), SessionScope.Status);

            Assert.That(await Has(repo, "27123456789.0_status"), Is.True);
            Assert.That(await Has(repo, "27123456789.0"), Is.False);
            Assert.That(await repo.ValidateSessionAsync(PeerPn, SessionScope.Status), Is.True);
            Assert.That(await repo.ValidateSessionAsync(PeerPn), Is.False);

            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle());
            Assert.That(await repo.ValidateSessionAsync(PeerPn), Is.True);

            await repo.DeleteSessionAsync(PeerPn, SessionScope.Default);
            Assert.That(await Has(repo, "27123456789.0"), Is.False);
            Assert.That(await Has(repo, "27123456789.0_status"), Is.True, "a default deletion leaves the status ratchet");

            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle());
            await repo.DeleteSessionAsync(PeerPn, SessionScope.Status);
            Assert.That(await Has(repo, "27123456789.0"), Is.True);
            Assert.That(await Has(repo, "27123456789.0_status"), Is.False);

            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle(), SessionScope.Status);
            await repo.DeleteSessionsAsync([PeerPn]);
            Assert.That(await Has(repo, "27123456789.0"), Is.False, "without a scope both ratchets go");
            Assert.That(await Has(repo, "27123456789.0_status"), Is.False);
        }

        [Test]
        public async Task StatusSession_DeleteResolvesAPnToItsLidRow()
        {
            var (repo, _) = NewRepo();
            await repo.LidMapping.StoreLidPnMappingsAsync([new LidMapping(PeerPn, PeerLid)]);
            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle(), SessionScope.Status);
            Assert.That(await Has(repo, "150641817182376_1.0_status"), Is.True, "stored under the LID once the mapping is known");

            await repo.DeleteSessionAsync(PeerPn, SessionScope.Status);
            Assert.That(await Has(repo, "150641817182376_1.0_status"), Is.False);
        }

        [Test]
        public async Task StatusSession_DecryptUsesTheStatusRowOnly()
        {
            var (repo, me) = NewRepo();
            var peer = Party.Create();
            var peerAddress = new ProtocolAddress(MePn);
            await new SessionBuilder(peer.Storage, peerAddress).InitOutGoingAsync(me.Bundle());
            var encrypted = await new SessionCipher(peer.Storage, peerAddress).EncryptAsync(new byte[] { 7, 7, 7 });
            Assert.That(encrypted.Type, Is.EqualTo(3), "a pre-key message");

            var plain = await repo.DecryptMessageAsync(PeerPn, "pkmsg", encrypted.Data, SessionScope.Status);

            Assert.That(plain.AsSpan(0, 3).ToArray(), Is.EqualTo(new byte[] { 7, 7, 7 }));
            Assert.That(await Has(repo, "27123456789.0_status"), Is.True);
            Assert.That(await Has(repo, "27123456789.0"), Is.False, "the chat ratchet is untouched");
        }

        [Test]
        public async Task StatusSession_MigrationMovesTheStatusRowAlongsideTheChatRow()
        {
            var (repo, _) = NewRepo();
            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle());
            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle(), SessionScope.Status);
            await repo.Keys.SetOneAsync(SignalKeyTypes.DeviceList, "27123456789", new[] { "0" });

            var result = await repo.MigrateSessionAsync(PeerPn, PeerLid);

            Assert.That(result, Is.EqualTo(new MigrateSessionResult(1, 0, 1)), "counted per device");
            Assert.That(await Has(repo, "27123456789.0"), Is.False);
            Assert.That(await Has(repo, "27123456789.0_status"), Is.False);
            Assert.That(await Has(repo, "150641817182376_1.0"), Is.True);
            Assert.That(await Has(repo, "150641817182376_1.0_status"), Is.True);
        }

        [Test]
        public async Task StatusSession_MigrationMovesAStatusRowWithoutAChatRow()
        {
            var (repo, _) = NewRepo();
            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle(), SessionScope.Status);
            await repo.Keys.SetOneAsync(SignalKeyTypes.DeviceList, "27123456789", new[] { "0" });

            var result = await repo.MigrateSessionAsync(PeerPn, PeerLid);

            Assert.That(result.Migrated, Is.EqualTo(1));
            Assert.That(await Has(repo, "150641817182376_1.0_status"), Is.True);
            Assert.That(await Has(repo, "150641817182376_1.0"), Is.False);
        }

        [Test]
        public async Task StatusSession_AChangedIdentityKeyClearsBothRatchets()
        {
            var (repo, _) = NewRepo();
            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle());
            await repo.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle(), SessionScope.Status);
            await repo.Storage.SaveIdentityAsync("27123456789.0", Curve.GenerateKeyPair().Public);
            Assert.That(await Has(repo, "27123456789.0"), Is.True, "a first-seen key is only stored");

            var changed = await repo.Storage.SaveIdentityAsync("27123456789.0", Curve.GenerateKeyPair().Public);

            Assert.That(changed, Is.True);
            Assert.That(await Has(repo, "27123456789.0"), Is.False);
            Assert.That(await Has(repo, "27123456789.0_status"), Is.False, "the identity key is shared between scopes");
        }

        [Test]
        public async Task StatusRetry_RecreatesOnlyTheStatusSession_OfTheAuthor()
        {
            using var rig = await ConnectedRig();
            await rig.Map(PeerPn, PeerLid); // sessions of a mapped PN live under its LID address
            await rig.Socket.Signal.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle());
            await rig.Socket.Signal.InjectE2ESessionAsync(PeerPn, Party.Create().Bundle(), SessionScope.Status);
            Assert.That(await Has(rig.Socket.Signal, "150641817182376_1.0_status"), Is.True);

            BinaryNode Failing() => StatusStanza("S7", children:
            [
                new BinaryNode("meta") { attrs = new() { ["session_scope"] = "status" } },
                BadEnc(),
            ]);
            rig.Server.Send(Failing());
            var first = rig.Server.WaitFor(n => n.tag == "receipt" && n.getattr("id") == "S7", "first retry");
            Assert.That(GetRetryCount(first), Is.EqualTo(1));
            Assert.That(first.getattr("class"), Is.EqualTo("status"));

            rig.Server.Send(Failing());
            var second = rig.Server.WaitFor(n => n.tag == "receipt" && n.getattr("id") == "S7" && GetRetryCount(n) == 2, "second retry");
            Assert.That(second.getattr("class"), Is.EqualTo("status"));
            Assert.That(second.getattr("participant"), Is.EqualTo(PeerPn));
            Assert.That(Children(second).Any(c => c.tag == "keys"), Is.True, "from the second request on the receipt carries keys");

            Assert.That(await Has(rig.Socket.Signal, "150641817182376_1.0_status"), Is.False, "the status session was recreated (deleted)");
            Assert.That(await Has(rig.Socket.Signal, "150641817182376_1.0"), Is.True, "the chat session is not touched");
        }

        // ================================================================== 3. retry receipts

        [Test]
        public async Task GroupRetry_UsesTheParticipantSession_NotTheGroup()
        {
            using var rig = await ConnectedRig();
            await rig.Socket.Signal.InjectE2ESessionAsync(PeerLid, Party.Create().Bundle());

            BinaryNode Failing() => Stanza("message", new() { ["from"] = Group, ["participant"] = PeerLid, ["id"] = "G1", ["t"] = Now(), ["type"] = "text", ["addressing_mode"] = "lid" }, BadEnc("skmsg"));
            rig.Server.Send(Failing());
            var first = rig.Server.WaitFor(n => n.tag == "receipt" && n.getattr("id") == "G1", "first retry");
            Assert.That(first.getattr("to"), Is.EqualTo(Group));
            Assert.That(first.getattr("participant"), Is.EqualTo(PeerLid));
            Assert.That(first.attrs.ContainsKey("class"), Is.False);

            rig.Server.Send(Failing());
            rig.Server.WaitFor(n => n.tag == "receipt" && n.getattr("id") == "G1" && GetRetryCount(n) == 2, "second retry");
            Assert.That(await Has(rig.Socket.Signal, "150641817182376_1.0"), Is.False, "the session with the participant was recreated");
        }

        [Test]
        public async Task CanonicalSessionJid_MapsAPnToItsLid_WithoutUsync()
        {
            using var rig = await ConnectedRig();
            Assert.That(await rig.Socket.Canonical(PeerPn), Is.EqualTo(PeerPn), "unknown PN stays, and no usync is attempted");
            await rig.Map(PeerPn, PeerLid);
            Assert.That(await rig.Socket.Canonical(PeerPn), Is.EqualTo(PeerLid));
            Assert.That(await rig.Socket.Canonical("27123456789:5@s.whatsapp.net"), Is.EqualTo("150641817182376:5@lid"));
            Assert.That(await rig.Socket.Canonical(PeerLid), Is.EqualTo(PeerLid));
            Assert.That(rig.Server.Count(n => n.tag == "iq"), Is.EqualTo(0), "no usync query");
        }

        [Test]
        public async Task LidMapping_LocalOnlyLookup_NeverCallsTheNetwork()
        {
            var calls = 0;
            var me = Party.Create();
            using var repo = new SignalRepository(me.Auth, pnToLid: pns =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<IReadOnlyList<LidMapping>?>(null);
            });

            Assert.That(await repo.LidMapping.GetLidForPnAsync(PeerPn, useUSync: false), Is.Null);
            Assert.That(calls, Is.EqualTo(0));
            Assert.That(await repo.LidMapping.GetLidForPnAsync(PeerPn), Is.Null);
            Assert.That(calls, Is.EqualTo(1), "the default lookup still asks the network");
        }

        [Test]
        public void RetryManager_TryIncrement_IsAnAtomicCheckAndIncrement()
        {
            var m = new MessageRetryManager(Quiet, 3);
            Assert.That(m.TryIncrement("a"), Is.EqualTo((true, 1)));
            Assert.That(m.TryIncrement("a"), Is.EqualTo((true, 2)));
            Assert.That(m.TryIncrement("a"), Is.EqualTo((true, 3)));
            Assert.That(m.TryIncrement("a"), Is.EqualTo((false, 3)), "the counter is untouched once the limit is reached");
            Assert.That(m.GetRetryCount("a"), Is.EqualTo(3));
            Assert.That(m.TryIncrement("b"), Is.EqualTo((true, 1)));
        }

        [Test]
        public void RetryManager_TryIncrement_ParallelCallsNeverPassTheLimit()
        {
            var m = new MessageRetryManager(Quiet, 5);
            var proceeded = 0;
            Parallel.For(0, 50, _ => { if (m.TryIncrement("a").Proceed) Interlocked.Increment(ref proceeded); });
            Assert.That(proceeded, Is.EqualTo(5));
            Assert.That(m.GetRetryCount("a"), Is.EqualTo(5));
        }

        [Test]
        public void RetryManager_RetryCacheKey_FallsBackToChatThenFrom()
        {
            Assert.That(MessageRetryManager.RetryCacheKey("M", "p@lid", "g@g.us", "g@g.us"), Is.EqualTo("M:p@lid"));
            Assert.That(MessageRetryManager.RetryCacheKey("M", "", "27@s.whatsapp.net", "x"), Is.EqualTo("M:27@s.whatsapp.net"));
            Assert.That(MessageRetryManager.RetryCacheKey("M", null, null, "from@s.whatsapp.net"), Is.EqualTo("M:from@s.whatsapp.net"));
        }

        [Test]
        public void RetryReceipt_CarriesTheStatusClassOnlyWhenAsked()
        {
            var node = Stanza("message", new() { ["id"] = "M", ["from"] = StatusJid, ["participant"] = PeerPn, ["t"] = "1" });
            Assert.That(RetryReceipt.Build(node, 1, 5).attrs.ContainsKey("class"), Is.False);
            Assert.That(RetryReceipt.Build(node, 1, 5, "status").getattr("class"), Is.EqualTo("status"));
        }

        // ================================================================== 5. message acks

        [Test]
        public async Task Ack_ForANewsletterMessage_StoresTheServerId_AndReportsServerAck()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("ack", new() { ["class"] = "message", ["from"] = "120363@newsletter", ["id"] = "N1", ["server_id"] = "777" }));

            Assert.That(SpinWait.SpinUntil(() => !rig.Updates.IsEmpty, Wait), Is.True);
            var update = rig.Updates.First().Single();
            Assert.That(update.Key.Id, Is.EqualTo("N1"));
            Assert.That(update.Update.Status, Is.EqualTo(WebMessageInfo.Types.Status.ServerAck));
            Assert.That(update.Update.Key.ServerId, Is.EqualTo("777"));
        }

        [Test]
        public async Task Ack_ForANewsletterEdit_OnlyCompletesTheMutation()
        {
            using var rig = await ConnectedRig();
            var pending = rig.Socket.Pending.Register(PendingMessageAcks.Key("120363@newsletter", "N2"), mutation: true)!;

            rig.Server.Send(Stanza("ack", new() { ["class"] = "message", ["from"] = "120363@newsletter", ["id"] = "N2", ["server_id"] = "5", ["edit"] = "3" }));

            var result = await pending.Result.WaitAsync(Wait);
            Assert.That(result.Ack!.getattr("edit"), Is.EqualTo("3"));
            await Task.Delay(200);
            Assert.That(rig.Updates, Is.Empty, "an edit ack is no delivery ack of the post");
        }

        [Test]
        public async Task Ack_ForANewsletterEdit_WithoutAPendingEntry_IsIgnored()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("ack", new() { ["class"] = "message", ["from"] = "120363@newsletter", ["id"] = "N3", ["server_id"] = "5", ["edit"] = "8" }));

            await Task.Delay(300);
            Assert.That(rig.Updates, Is.Empty);
        }

        [Test]
        public async Task Ack_CompletesThePendingAckOfTheSameChatAndId()
        {
            using var rig = await ConnectedRig();
            var pending = rig.Socket.Pending.Register(PendingMessageAcks.Key("27123456789:4@s.whatsapp.net", "P1"), false)!;
            var other = rig.Socket.Pending.Register(PendingMessageAcks.Key("27999@s.whatsapp.net", "P1"), false)!;

            rig.Server.Send(Stanza("ack", new() { ["class"] = "message", ["from"] = PeerPn, ["id"] = "P1" }));

            var result = await pending.Result.WaitAsync(Wait);
            Assert.That(result.Ack!.getattr("from"), Is.EqualTo(PeerPn), "keys use the normalized jid");
            Assert.That(other.Result.IsCompleted, Is.False, "the same id in another chat is a different message");
            Assert.That(rig.Socket.Pending.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task Ack_WithAnError_StillReportsAnErrorUpdate()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("ack", new() { ["class"] = "message", ["from"] = PeerPn, ["id"] = "E1", ["error"] = "421" }));

            Assert.That(SpinWait.SpinUntil(() => !rig.Updates.IsEmpty, Wait), Is.True);
            var update = rig.Updates.First().Single();
            Assert.That(update.Update.Status, Is.EqualTo(WebMessageInfo.Types.Status.Error));
            Assert.That(update.Update.MessageStubParameters, Is.EqualTo(new[] { "421" }));
        }

        [Test]
        public void PendingAcks_FinishAll_EndsEveryEntryWithTheError()
        {
            var acks = new PendingMessageAcks();
            var a = acks.Register("a", false)!;
            Assert.That(acks.Register("a", false), Is.Null, "one entry per key");
            acks.FinishAll(new IOException("closed"));
            Assert.That(a.Result.IsCompletedSuccessfully, Is.True);
            Assert.That(a.Result.Result.Error, Is.TypeOf<IOException>());
            Assert.That(acks.Count, Is.EqualTo(0));
        }

        // ================================================================== 6. receipts

        private static BinaryNode Item(string id) => new("item") { attrs = new() { ["id"] = id } };

        [Test]
        public async Task Receipt_ForADirectChat_EmitsTheStatusAndAReceiptUpdate_WithoutMessageTimestamp()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("receipt", new() { ["from"] = PeerPn, ["id"] = "R1", ["type"] = "read", ["t"] = "1700000000" }, new BinaryNode("list") { content = new[] { Item("R2") } }));

            Assert.That(SpinWait.SpinUntil(() => !rig.Receipts.IsEmpty && !rig.Updates.IsEmpty, Wait), Is.True);
            var updates = rig.Updates.First();
            Assert.That(updates.Select(u => u.Key.Id), Is.EqualTo(new[] { "R1", "R2" }));
            Assert.That(updates.All(u => u.Update.Status == WebMessageInfo.Types.Status.Read), Is.True);

            var receipts = rig.Receipts.First();
            Assert.That(receipts.Select(r => r.Key.Id), Is.EqualTo(new[] { "R1", "R2" }));
            Assert.That(receipts.All(r => r.Receipt.UserJid == PeerPn && r.Receipt.ReadTimestamp == 1700000000 && r.Receipt.ReceiptTimestamp == 0), Is.True);
            Assert.That(receipts[0].Key.RemoteJid, Is.EqualTo(PeerPn));
            Assert.That(rig.Ack("R1").getattr("class"), Is.EqualTo("receipt"));
        }

        [TestCase("delivery", "receipt")]
        [TestCase("read", "read")]
        [TestCase("played", "played")]
        public async Task Receipt_ForADirectChat_UsesTheMatchingTimestampField(string type, string field)
        {
            using var rig = await ConnectedRig();
            var attrs = new Dictionary<string, string> { ["from"] = PeerPn, ["id"] = "R3", ["t"] = "1700000001" };
            if (type != "delivery") attrs["type"] = type;
            rig.Server.Send(Stanza("receipt", attrs));

            Assert.That(SpinWait.SpinUntil(() => !rig.Receipts.IsEmpty, Wait), Is.True);
            var receipt = rig.Receipts.First().Single().Receipt;
            Assert.That(field switch { "receipt" => receipt.ReceiptTimestamp, "read" => receipt.ReadTimestamp, _ => receipt.PlayedTimestamp }, Is.EqualTo(1700000001));
        }

        [TestCase("")]
        [TestCase("abc")]
        [TestCase("0")]
        [TestCase("-5")]
        [TestCase("1.5")]
        public async Task Receipt_WithAnInvalidTime_EmitsNoReceiptUpdate_AndIsStillAcked(string t)
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("receipt", new() { ["from"] = PeerPn, ["id"] = "R4", ["type"] = "read", ["t"] = t }));

            Assert.That(rig.Ack("R4").getattr("class"), Is.EqualTo("receipt"));
            Assert.That(SpinWait.SpinUntil(() => !rig.Updates.IsEmpty, Wait), Is.True, "the status update does not depend on the time");
            Assert.That(rig.Receipts, Is.Empty);
        }

        [Test]
        public async Task Receipt_WithoutATimeAttribute_DoesNotThrow()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("receipt", new() { ["from"] = Group, ["participant"] = PeerLid, ["id"] = "R5", ["type"] = "read" }));

            Assert.That(rig.Ack("R5").getattr("class"), Is.EqualTo("receipt"));
            Assert.That(rig.Receipts, Is.Empty);
        }

        [Test]
        public async Task Receipt_ForAGroup_NamesTheParticipant()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("receipt", new() { ["from"] = Group, ["participant"] = PeerLid, ["id"] = "R6", ["type"] = "read", ["t"] = "1700000002" }));

            Assert.That(SpinWait.SpinUntil(() => !rig.Receipts.IsEmpty, Wait), Is.True);
            var update = rig.Receipts.First().Single();
            Assert.That(update.Key.RemoteJid, Is.EqualTo(Group));
            Assert.That(update.Receipt.UserJid, Is.EqualTo(PeerLid), "the participant, not the group");
            Assert.That(update.Receipt.ReadTimestamp, Is.EqualTo(1700000002));
        }

        [Test]
        public async Task Receipt_ForAStatusBroadcast_IsReportedLikeAGroup()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("receipt", new() { ["from"] = StatusJid, ["participant"] = PeerPn, ["id"] = "R7", ["t"] = "1700000003" }));

            Assert.That(SpinWait.SpinUntil(() => !rig.Receipts.IsEmpty, Wait), Is.True);
            var update = rig.Receipts.First().Single();
            Assert.That(update.Receipt.UserJid, Is.EqualTo(PeerPn));
            Assert.That(update.Receipt.ReceiptTimestamp, Is.EqualTo(1700000003));
            Assert.That(rig.Updates, Is.Empty, "no messages.update for broadcasts");
        }

        // ================================================================== 7. server_sync

        private static BinaryNode Collection(string name) => new("collection") { attrs = new() { ["name"] = name, ["version"] = "3" } };

        [Test]
        public async Task ServerSync_ResyncsEveryCollection_Deduplicated_AndAcksRightAway()
        {
            using var rig = await ConnectedRig();
            rig.Server.Send(Stanza("notification", new() { ["from"] = "s.whatsapp.net", ["id"] = "SS1", ["type"] = "server_sync", ["t"] = Now() },
                Collection("regular_low"), Collection("regular_high"), Collection("regular_low")));

            // acked without waiting for the (never answered) sync queries
            Assert.That(rig.Ack("SS1").getattr("class"), Is.EqualTo("notification"));

            IEnumerable<string> SyncNames() => rig.Server.Received
                .Where(n => n.tag == "iq" && n.getattr("xmlns") == "w:sync:app:state")
                .SelectMany(Children).SelectMany(Children).Where(c => c.tag == "collection").Select(c => c.getattr("name")!);
            Assert.That(SpinWait.SpinUntil(() => SyncNames().Distinct().Count() >= 2, Wait), Is.True);
            await Task.Delay(200);
            Assert.That(SyncNames().OrderBy(n => n), Is.EqualTo(new[] { "regular_high", "regular_low" }), "one sync per distinct collection");
        }

        // ================================================================== 8. picture notifications

        private static BinaryNode Picture(string from, BinaryNode child)
            => Stanza("notification", new() { ["from"] = from, ["id"] = "PIC", ["type"] = "picture", ["t"] = Now() }, child);

        private static async Task<IReadOnlyList<ContactModel>> SendAndAwaitContactUpdate(Rig rig, BinaryNode stanza)
        {
            var tcs = new TaskCompletionSource<IReadOnlyList<ContactModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var tap = rig.Socket.EV.OnSync(BaileysEvents.ContactsUpdate, c => tcs.TrySetResult(c));
            rig.Server.Send(stanza);
            return await tcs.Task.WaitAsync(Wait);
        }

        [Test]
        public async Task Picture_UsesTheJidOfTheChild_NotTheSender()
        {
            using var rig = await ConnectedRig();
            rig.State.Contacts[PeerPn] = new ContactModel { ID = PeerPn };
            rig.State.Contacts["27555@s.whatsapp.net"] = new ContactModel { ID = "27555@s.whatsapp.net" };

            var update = await SendAndAwaitContactUpdate(rig, Picture("27555@s.whatsapp.net", new BinaryNode("set") { attrs = new() { ["jid"] = PeerPn, ["id"] = "99" } }));

            Assert.That(update.Single().ID, Is.EqualTo(PeerPn));
            Assert.That(update.Single().ImgUrl, Is.EqualTo("changed"));
        }

        [Test]
        public async Task Picture_WithoutAChildJid_FallsBackToFrom_AndDeleteMeansRemoved()
        {
            using var rig = await ConnectedRig();
            rig.State.Contacts[PeerPn] = new ContactModel { ID = PeerPn };

            var update = await SendAndAwaitContactUpdate(rig, Picture(PeerPn, new BinaryNode("delete")));

            Assert.That(update.Single().ImgUrl, Is.EqualTo("removed"));
        }

        [Test]
        public async Task Picture_ForAnIgnoredTarget_IsDropped()
        {
            using var rig = await ConnectedRig(jid => jid == PeerPn);
            rig.State.Contacts[PeerPn] = new ContactModel { ID = PeerPn };
            var seen = 0;
            using var tap = rig.Socket.EV.OnSync(BaileysEvents.ContactsUpdate, _ => Interlocked.Increment(ref seen));

            rig.Server.Send(Picture("27555@s.whatsapp.net", new BinaryNode("set") { attrs = new() { ["jid"] = PeerPn, ["id"] = "1" } }));

            Assert.That(rig.Ack("PIC").getattr("class"), Is.EqualTo("notification"));
            await Task.Delay(200);
            Assert.That(seen, Is.EqualTo(0));
        }

        [Test]
        public async Task Picture_ThatIsNeitherSetNorDelete_ChangesNothing()
        {
            using var rig = await ConnectedRig();
            rig.State.Contacts[PeerPn] = new ContactModel { ID = PeerPn };
            var seen = 0;
            using var tap = rig.Socket.EV.OnSync(BaileysEvents.ContactsUpdate, _ => Interlocked.Increment(ref seen));

            rig.Server.Send(Picture(PeerPn, new BinaryNode("request")));

            Assert.That(rig.Ack("PIC").getattr("class"), Is.EqualTo("notification"));
            await Task.Delay(200);
            Assert.That(seen, Is.EqualTo(0));
            Assert.That(rig.State.Contacts[PeerPn].ImgUrl, Is.Null);
        }

        // ================================================================== 17. notification default

        [TestCase("business")]
        [TestCase("contacts")]
        [TestCase("something_new")]
        public async Task Notification_OfAnUnhandledType_IsAckedAndNotLoggedAsAWarning(string type)
        {
            var log = new RecordingLogger();
            using var rig = await ConnectedRig(logger: log);

            rig.Server.Send(Stanza("notification", new() { ["from"] = "s.whatsapp.net", ["id"] = "UN-" + type, ["type"] = type, ["t"] = Now() }));

            Assert.That(rig.Ack("UN-" + type).getattr("class"), Is.EqualTo("notification"));
            Assert.That(log.Warnings.Where(w => w.Contains("not been implemented")), Is.Empty, "unknown notification types are ignored silently");
        }
    }
}
