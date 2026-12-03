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

        private static (Party alice, Party bob, SessionCipher aliceToBob, SessionCipher bobToAlice) EstablishSession(bool includePreKey = true)
        {
            var alice = Party.Create();
            var bob = Party.Create();
            new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoing(bob.Bundle(includePreKey));
            return (alice, bob,
                new SessionCipher(alice.Storage, new ProtocolAddress(BobJid)),
                new SessionCipher(bob.Storage, new ProtocolAddress(AliceJid)));
        }

        [Test]
        public void OneToOne_PreKeyMessage_ThenReplies()
        {
            var (_, bob, aliceToBob, bobToAlice) = EstablishSession();

            var first = aliceToBob.Encrypt(Bytes("hello bob"));
            Assert.That(first.Type, Is.EqualTo(3), "first message must be a pre-key message");
            Assert.That(Text(bobToAlice.DecryptPreKeyWhisperMessage(first.Data)), Is.EqualTo("hello bob"));
            Assert.That(bob.Auth.Keys.Get<PreKeyPair>("1"), Is.Null, "one-time pre-key must be consumed");

            var reply = bobToAlice.Encrypt(Bytes("hello alice"));
            Assert.That(reply.Type, Is.EqualTo(1));
            Assert.That(Text(aliceToBob.DecryptWhisperMessage(reply.Data)), Is.EqualTo("hello alice"));

            for (var i = 0; i < 6; i++)
            {
                var a = aliceToBob.Encrypt(Bytes($"a{i}"));
                Assert.That(a.Type, Is.EqualTo(1));
                Assert.That(Text(bobToAlice.DecryptWhisperMessage(a.Data)), Is.EqualTo($"a{i}"));
                var b = bobToAlice.Encrypt(Bytes($"b{i}"));
                Assert.That(Text(aliceToBob.DecryptWhisperMessage(b.Data)), Is.EqualTo($"b{i}"));
            }
        }

        [Test]
        public void OneToOne_WithoutOneTimePreKey()
        {
            var (_, _, aliceToBob, bobToAlice) = EstablishSession(includePreKey: false);
            var first = aliceToBob.Encrypt(Bytes("no prekey"));
            Assert.That(Text(bobToAlice.DecryptPreKeyWhisperMessage(first.Data)), Is.EqualTo("no prekey"));
            var reply = bobToAlice.Encrypt(Bytes("ok"));
            Assert.That(Text(aliceToBob.DecryptWhisperMessage(reply.Data)), Is.EqualTo("ok"));
        }

        [Test]
        public void OneToOne_OutOfOrderDelivery()
        {
            var (_, _, aliceToBob, bobToAlice) = EstablishSession();

            // Several pre-key messages before any reply, delivered in reverse order.
            var p = Enumerable.Range(0, 3).Select(i => aliceToBob.Encrypt(Bytes($"p{i}"))).ToList();
            Assert.That(p.All(x => x.Type == 3));
            Assert.That(Text(bobToAlice.DecryptPreKeyWhisperMessage(p[2].Data)), Is.EqualTo("p2"));
            Assert.That(Text(bobToAlice.DecryptPreKeyWhisperMessage(p[0].Data)), Is.EqualTo("p0"));
            Assert.That(Text(bobToAlice.DecryptPreKeyWhisperMessage(p[1].Data)), Is.EqualTo("p1"));

            var reply = bobToAlice.Encrypt(Bytes("reply"));
            Assert.That(Text(aliceToBob.DecryptWhisperMessage(reply.Data)), Is.EqualTo("reply"));

            // Alice -> Bob out of order on a normal session.
            var a = Enumerable.Range(0, 4).Select(i => aliceToBob.Encrypt(Bytes($"a{i}"))).ToList();
            foreach (var i in new[] { 3, 0, 2, 1 })
                Assert.That(Text(bobToAlice.DecryptWhisperMessage(a[i].Data)), Is.EqualTo($"a{i}"));

            // Bob -> Alice out of order, across a ratchet step.
            var b = Enumerable.Range(0, 4).Select(i => bobToAlice.Encrypt(Bytes($"b{i}"))).ToList();
            foreach (var i in new[] { 1, 3, 0, 2 })
                Assert.That(Text(aliceToBob.DecryptWhisperMessage(b[i].Data)), Is.EqualTo($"b{i}"));

            // Messages delayed across a ratchet: Alice sends, Bob replies (new ratchet), Alice sends again.
            var late = aliceToBob.Encrypt(Bytes("late"));
            var later = aliceToBob.Encrypt(Bytes("later"));
            Assert.That(Text(bobToAlice.DecryptWhisperMessage(later.Data)), Is.EqualTo("later"));
            var r2 = bobToAlice.Encrypt(Bytes("r2"));
            Assert.That(Text(aliceToBob.DecryptWhisperMessage(r2.Data)), Is.EqualTo("r2"));
            var fresh = aliceToBob.Encrypt(Bytes("fresh"));
            Assert.That(Text(bobToAlice.DecryptWhisperMessage(fresh.Data)), Is.EqualTo("fresh"));
            Assert.That(Text(bobToAlice.DecryptWhisperMessage(late.Data)), Is.EqualTo("late"));
        }

        [Test]
        public void OneToOne_ReplayAndTamperingAreRejected()
        {
            var (_, _, aliceToBob, bobToAlice) = EstablishSession();
            bobToAlice.DecryptPreKeyWhisperMessage(aliceToBob.Encrypt(Bytes("x")).Data);
            aliceToBob.DecryptWhisperMessage(bobToAlice.Encrypt(Bytes("y")).Data);

            var msg = aliceToBob.Encrypt(Bytes("secret"));
            var tampered = (byte[])msg.Data.Clone();
            tampered[^1] ^= 0x01; // flip a bit in the MAC
            Assert.That(() => { bobToAlice.DecryptWhisperMessage(tampered); }, Throws.TypeOf<SessionError>());

            var tamperedBody = (byte[])msg.Data.Clone();
            tamperedBody[tamperedBody.Length / 2] ^= 0x01;
            Assert.That(() => { bobToAlice.DecryptWhisperMessage(tamperedBody); }, Throws.Exception);

            // The failed attempts must not have damaged the session: the genuine message still decrypts once.
            Assert.That(Text(bobToAlice.DecryptWhisperMessage(msg.Data)), Is.EqualTo("secret"));
            Assert.That(() => { bobToAlice.DecryptWhisperMessage(msg.Data); }, Throws.TypeOf<SessionError>(), "replay");
        }

        [Test]
        public void NoSession_ThrowsSessionError()
        {
            var alice = Party.Create();
            var cipher = new SessionCipher(alice.Storage, new ProtocolAddress(BobJid));
            Assert.That(() => { cipher.DecryptWhisperMessage(new byte[40]); }, Throws.TypeOf<SessionError>());
            Assert.That(() => { cipher.Encrypt(Bytes("x")); }, Throws.TypeOf<SessionError>());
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
        public void InitOutgoing_BadSignedPreKeySignature_LogsWarningAndStillCreatesSession()
        {
            var alice = Party.Create();
            var bob = Party.Create();
            var log = new WarningRecorder();
            alice.Storage.Logger = log;
            var bundle = bob.Bundle();
            bundle.SignedPreKey.Signature = (byte[])bundle.SignedPreKey.Signature.Clone();
            bundle.SignedPreKey.Signature[10] ^= 0x01;

            SessionRecord? record = null;
            Assert.That(() => { record = new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoing(bundle); }, Throws.Nothing);
            Assert.That(record?.GetOpenSession(), Is.Not.Null);
            Assert.That(log.Warnings, Has.Count.EqualTo(1));
            Assert.That(log.Warnings[0], Does.Contain("signed pre-key"));

            // Signed by a different identity key: also only a warning.
            var mallory = Party.Create();
            var forged = bob.Bundle();
            forged.IdentityKey = CryptoUtils.GenerateSignalPubKey(mallory.Auth.Creds.SignedIdentityKey.Public);
            Assert.That(() => { new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoing(forged); }, Throws.Nothing);
            Assert.That(log.Warnings, Has.Count.EqualTo(2));
        }

        [Test]
        public void InitOutgoing_ValidSignature_LogsNothing()
        {
            var alice = Party.Create();
            var bob = Party.Create();
            var log = new WarningRecorder();
            alice.Storage.Logger = log;
            new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoing(bob.Bundle());
            Assert.That(log.Warnings, Is.Empty);
        }

        [Test]
        public void SessionsDoNotShareRatchetKeys()
        {
            // Regression: a process-wide static ratchet key used to be reused for every session.
            var alice = Party.Create();
            var bob = Party.Create();
            var carol = Party.Create();
            var recB = new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoing(bob.Bundle());
            var recC = new SessionBuilder(alice.Storage, new ProtocolAddress("27333333333@s.whatsapp.net")).InitOutGoing(carol.Bundle());
            var sb = recB.GetOpenSession()!;
            var sc = recC.GetOpenSession()!;
            Assert.That(sb.CurrentRatchet.EphemeralKeyPair.Public, Is.Not.EqualTo(sc.CurrentRatchet.EphemeralKeyPair.Public));
            Assert.That(sb.IndexInfo.BaseKey, Is.Not.EqualTo(sc.IndexInfo.BaseKey));
        }

        [Test]
        public void SessionRecord_RemoveOldSessions_TrimsToLimit()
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
        public void AddressQueue_SerializesWorkPerKey()
        {
            var queue = new AddressQueue();
            var inside = 0;
            var overlap = false;
            var counter = 0;
            var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                {
                    queue.Run("same", () =>
                    {
                        if (Interlocked.Increment(ref inside) != 1) overlap = true;
                        counter++;
                        Interlocked.Decrement(ref inside);
                    });
                }
            })).ToArray();
            Task.WaitAll(tasks);
            Assert.That(overlap, Is.False);
            Assert.That(counter, Is.EqualTo(1600));
        }

        [Test]
        public void ConcurrentEncryptsOnOneAddress_ProduceDistinctCounters()
        {
            var (_, _, aliceToBob, bobToAlice) = EstablishSession();
            var results = new System.Collections.Concurrent.ConcurrentBag<byte[]>();
            Parallel.For(0, 20, i => results.Add(aliceToBob.Encrypt(Bytes($"m{i}")).Data));
            var texts = new List<string>();
            foreach (var data in results)
                texts.Add(Text(bobToAlice.DecryptPreKeyWhisperMessage(data)));
            Assert.That(texts.Distinct().Count(), Is.EqualTo(20));
        }

    }
}
