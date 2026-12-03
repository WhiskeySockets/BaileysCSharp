using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests.Signal
{
    /// <summary>Alice/Bob one-to-one sessions: in-memory stores, fresh identities, no fixtures.</summary>
    public class LibSignalSessionTests
    {
        private const string AliceJid = "27111111111@s.whatsapp.net";
        private const string BobJid = "27222222222@s.whatsapp.net";

        private static byte[] Bytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);
        private static string Text(byte[] data) => System.Text.Encoding.UTF8.GetString(data);

        private static async Task<(Party alice, Party bob, SessionCipher aliceToBob, SessionCipher bobToAlice)> EstablishSession(bool includePreKey = true)
        {
            var alice = Party.Create();
            var bob = Party.Create();
            await new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoingAsync(bob.Bundle(includePreKey));
            return (alice, bob,
                new SessionCipher(alice.Storage, new ProtocolAddress(BobJid)),
                new SessionCipher(bob.Storage, new ProtocolAddress(AliceJid)));
        }

        [Test]
        public async Task OneToOne_PreKeyMessage_ThenReplies()
        {
            var (_, bob, aliceToBob, bobToAlice) = await EstablishSession();

            var first = await aliceToBob.EncryptAsync(Bytes("hello bob"));
            Assert.That(first.Type, Is.EqualTo(3), "first message must be a pre-key message");
            Assert.That(Text(await bobToAlice.DecryptPreKeyWhisperMessageAsync(first.Data)), Is.EqualTo("hello bob"));
            Assert.That(await bob.Auth.Keys.GetOneAsync(SignalKeyTypes.PreKey, "1"), Is.Null, "one-time pre-key must be consumed");

            var reply = await bobToAlice.EncryptAsync(Bytes("hello alice"));
            Assert.That(reply.Type, Is.EqualTo(1));
            Assert.That(Text(await aliceToBob.DecryptWhisperMessageAsync(reply.Data)), Is.EqualTo("hello alice"));

            for (var i = 0; i < 6; i++)
            {
                var a = await aliceToBob.EncryptAsync(Bytes($"a{i}"));
                Assert.That(a.Type, Is.EqualTo(1));
                Assert.That(Text(await bobToAlice.DecryptWhisperMessageAsync(a.Data)), Is.EqualTo($"a{i}"));
                var b = await bobToAlice.EncryptAsync(Bytes($"b{i}"));
                Assert.That(Text(await aliceToBob.DecryptWhisperMessageAsync(b.Data)), Is.EqualTo($"b{i}"));
            }
        }

        [Test]
        public async Task OneToOne_WithoutOneTimePreKey()
        {
            var (_, _, aliceToBob, bobToAlice) = await EstablishSession(includePreKey: false);
            var first = await aliceToBob.EncryptAsync(Bytes("no prekey"));
            Assert.That(Text(await bobToAlice.DecryptPreKeyWhisperMessageAsync(first.Data)), Is.EqualTo("no prekey"));
            var reply = await bobToAlice.EncryptAsync(Bytes("ok"));
            Assert.That(Text(await aliceToBob.DecryptWhisperMessageAsync(reply.Data)), Is.EqualTo("ok"));
        }

        [Test]
        public async Task OneToOne_OutOfOrderDelivery()
        {
            var (_, _, aliceToBob, bobToAlice) = await EstablishSession();

            // Several pre-key messages before any reply, delivered in reverse order.
            var p = new List<BaileysCSharp.Core.Types.Messages.EncryptData>();
            for (var i = 0; i < 3; i++) p.Add(await aliceToBob.EncryptAsync(Bytes($"p{i}")));
            Assert.That(p.All(x => x.Type == 3));
            Assert.That(Text(await bobToAlice.DecryptPreKeyWhisperMessageAsync(p[2].Data)), Is.EqualTo("p2"));
            Assert.That(Text(await bobToAlice.DecryptPreKeyWhisperMessageAsync(p[0].Data)), Is.EqualTo("p0"));
            Assert.That(Text(await bobToAlice.DecryptPreKeyWhisperMessageAsync(p[1].Data)), Is.EqualTo("p1"));

            var reply = await bobToAlice.EncryptAsync(Bytes("reply"));
            Assert.That(Text(await aliceToBob.DecryptWhisperMessageAsync(reply.Data)), Is.EqualTo("reply"));

            // Alice -> Bob out of order on a normal session.
            var a = new List<BaileysCSharp.Core.Types.Messages.EncryptData>();
            for (var i = 0; i < 4; i++) a.Add(await aliceToBob.EncryptAsync(Bytes($"a{i}")));
            foreach (var i in new[] { 3, 0, 2, 1 })
                Assert.That(Text(await bobToAlice.DecryptWhisperMessageAsync(a[i].Data)), Is.EqualTo($"a{i}"));

            // Bob -> Alice out of order, across a ratchet step.
            var b = new List<BaileysCSharp.Core.Types.Messages.EncryptData>();
            for (var i = 0; i < 4; i++) b.Add(await bobToAlice.EncryptAsync(Bytes($"b{i}")));
            foreach (var i in new[] { 1, 3, 0, 2 })
                Assert.That(Text(await aliceToBob.DecryptWhisperMessageAsync(b[i].Data)), Is.EqualTo($"b{i}"));

            // Messages delayed across a ratchet: Alice sends, Bob replies (new ratchet), Alice sends again.
            var late = await aliceToBob.EncryptAsync(Bytes("late"));
            var later = await aliceToBob.EncryptAsync(Bytes("later"));
            Assert.That(Text(await bobToAlice.DecryptWhisperMessageAsync(later.Data)), Is.EqualTo("later"));
            var r2 = await bobToAlice.EncryptAsync(Bytes("r2"));
            Assert.That(Text(await aliceToBob.DecryptWhisperMessageAsync(r2.Data)), Is.EqualTo("r2"));
            var fresh = await aliceToBob.EncryptAsync(Bytes("fresh"));
            Assert.That(Text(await bobToAlice.DecryptWhisperMessageAsync(fresh.Data)), Is.EqualTo("fresh"));
            Assert.That(Text(await bobToAlice.DecryptWhisperMessageAsync(late.Data)), Is.EqualTo("late"));
        }

        [Test]
        public async Task OneToOne_ReplayAndTamperingAreRejected()
        {
            var (_, _, aliceToBob, bobToAlice) = await EstablishSession();
            await bobToAlice.DecryptPreKeyWhisperMessageAsync((await aliceToBob.EncryptAsync(Bytes("x"))).Data);
            await aliceToBob.DecryptWhisperMessageAsync((await bobToAlice.EncryptAsync(Bytes("y"))).Data);

            var msg = await aliceToBob.EncryptAsync(Bytes("secret"));
            var tampered = (byte[])msg.Data.Clone();
            tampered[^1] ^= 0x01; // flip a bit in the MAC
            await Assert.ThatAsync(() => bobToAlice.DecryptWhisperMessageAsync(tampered), Throws.TypeOf<SessionError>());

            var tamperedBody = (byte[])msg.Data.Clone();
            tamperedBody[tamperedBody.Length / 2] ^= 0x01;
            await Assert.ThatAsync(() => bobToAlice.DecryptWhisperMessageAsync(tamperedBody), Throws.Exception);

            // The failed attempts must not have damaged the session: the genuine message still decrypts once.
            Assert.That(Text(await bobToAlice.DecryptWhisperMessageAsync(msg.Data)), Is.EqualTo("secret"));
            await Assert.ThatAsync(() => bobToAlice.DecryptWhisperMessageAsync(msg.Data), Throws.TypeOf<SessionError>(), "replay");
        }

        [Test]
        public async Task NoSession_ThrowsSessionError()
        {
            var alice = Party.Create();
            var cipher = new SessionCipher(alice.Storage, new ProtocolAddress(BobJid));
            await Assert.ThatAsync(() => cipher.DecryptWhisperMessageAsync(new byte[40]), Throws.TypeOf<SessionError>());
            await Assert.ThatAsync(() => cipher.EncryptAsync(Bytes("x")), Throws.TypeOf<SessionError>());
        }

        private sealed class WarningRecorder : BaileysCSharp.Core.Logging.ILogger
        {
            public List<string> Warnings { get; } = new();
            public BaileysCSharp.Core.Logging.LogLevel Level { get; set; }
            public void Debug(object? obj, string message) { }
            public void Debug(string message) { }
            public void Error(Exception ex, string message) { }
            public void Error(object? obj, string message) { }
            public void Error(string message) { }
            public void Info(object? obj, string message) { }
            public void Info(string message) { }
            public void Raw(object obj, string message) { }
            public void Trace(object? obj, string message) { }
            public void Trace(string message) { }
            public void Warn(object? obj, string message) => Warnings.Add(message);
            public void Warn(string message) => Warnings.Add(message);
        }

        [Test]
        public async Task InitOutgoing_BadSignedPreKeySignature_LogsWarningAndStillCreatesSession()
        {
            var alice = Party.Create();
            var bob = Party.Create();
            var log = new WarningRecorder();
            alice.Storage.Logger = log;
            var bundle = bob.Bundle();
            bundle.SignedPreKey.Signature = (byte[])bundle.SignedPreKey.Signature.Clone();
            bundle.SignedPreKey.Signature[10] ^= 0x01;

            SessionRecord? record = null;
            Assert.That(async () => { record = await new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoingAsync(bundle); }, Throws.Nothing);
            Assert.That(record?.GetOpenSession(), Is.Not.Null);
            Assert.That(log.Warnings, Has.Count.EqualTo(1));
            Assert.That(log.Warnings[0], Does.Contain("signed pre-key"));

            // Signed by a different identity key: also only a warning.
            var mallory = Party.Create();
            var forged = bob.Bundle();
            forged.IdentityKey = CryptoUtils.GenerateSignalPubKey(mallory.Auth.Creds.SignedIdentityKey.Public);
            Assert.That(async () => { await new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoingAsync(forged); }, Throws.Nothing);
            Assert.That(log.Warnings, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task InitOutgoing_ValidSignature_LogsNothing()
        {
            var alice = Party.Create();
            var bob = Party.Create();
            var log = new WarningRecorder();
            alice.Storage.Logger = log;
            await new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoingAsync(bob.Bundle());
            Assert.That(log.Warnings, Is.Empty);
        }

        [Test]
        public async Task SessionsDoNotShareRatchetKeys()
        {
            // Regression: a process-wide static ratchet key used to be reused for every session.
            var alice = Party.Create();
            var bob = Party.Create();
            var carol = Party.Create();
            var recB = await new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoingAsync(bob.Bundle());
            var recC = await new SessionBuilder(alice.Storage, new ProtocolAddress("27333333333@s.whatsapp.net")).InitOutGoingAsync(carol.Bundle());
            var sb = recB.GetOpenSession()!;
            var sc = recC.GetOpenSession()!;
            Assert.That(sb.CurrentRatchet.EphemeralKeyPair.Public, Is.Not.EqualTo(sc.CurrentRatchet.EphemeralKeyPair.Public));
            Assert.That(sb.IndexInfo.BaseKey, Is.Not.EqualTo(sc.IndexInfo.BaseKey));
        }

        [Test]
        public async Task SessionRecord_RemoveOldSessions_TrimsToLimit()
        {
            var record = new SessionRecord();
            for (var i = 0; i < 50; i++)
            {
                var s = new Session
                {
                    IndexInfo = new IndexInfo { BaseKey = [(byte)i, 1, 2], Closed = 1000 + i, Used = i }
                };
                record.SetSession(s);
            }
            record.SetSession(new Session { IndexInfo = new IndexInfo { BaseKey = [200, 1], Closed = -1 } });
            record.RemoveOldSessions();
            Assert.That(record.Sessions.Count, Is.EqualTo(40));
            Assert.That(record.GetOpenSession(), Is.Not.Null, "the open session must survive");
            Assert.That(record.Sessions.Values.Count(s => s.IndexInfo.Closed == 1000), Is.EqualTo(0), "oldest closed sessions go first");
        }

        [Test]
        public async Task AddressQueue_SerializesWorkPerKey()
        {
            var queue = new AddressQueue();
            var inside = 0;
            var overlap = false;
            var counter = 0;
            var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                for (var i = 0; i < 200; i++)
                {
                    await queue.RunAsync("same", async () =>
                    {
                        if (Interlocked.Increment(ref inside) != 1) overlap = true;
                        counter++;
                        await Task.Yield();
                        Interlocked.Decrement(ref inside);
                    });
                }
            })).ToArray();
            await Task.WhenAll(tasks);
            Assert.That(overlap, Is.False);
            Assert.That(counter, Is.EqualTo(1600));
        }

        [Test]
        public async Task ConcurrentEncryptsOnOneAddress_ProduceDistinctCounters()
        {
            var (_, _, aliceToBob, bobToAlice) = await EstablishSession();
            var results = new System.Collections.Concurrent.ConcurrentBag<byte[]>();
            await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () => results.Add((await aliceToBob.EncryptAsync(Bytes($"m{i}"))).Data))));
            var texts = new List<string>();
            foreach (var data in results)
                texts.Add(Text(await bobToAlice.DecryptPreKeyWhisperMessageAsync(data)));
            Assert.That(texts.Distinct().Count(), Is.EqualTo(20));
        }

    }
}
