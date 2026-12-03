using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests
{
    /// <summary>
    /// Self-contained signal tests: in-memory key stores, freshly generated identities, no fixtures.
    /// </summary>
    public class SignalRoundTripTests
    {
        private const string AliceJid = "27111111111@s.whatsapp.net";
        private const string BobJid = "27222222222@s.whatsapp.net";

        private class Party
        {
            public AuthenticationState Auth = null!;
            public SignalStorage Storage = null!;
            public PreKeyPair PreKey = null!;

            public static Party Create(ISignalKeySource? keySource = null)
            {
                var creds = AuthenticationUtils.InitAuthCreds();
                var keys = new MemoryKeyStore();
                var auth = new AuthenticationState { Creds = creds, Keys = keys };
                var preKey = new PreKeyPair(1, Curve.GenerateKeyPair());
                keys.Set("1", preKey);
                return new Party { Auth = auth, Storage = new SignalStorage(auth, keySource), PreKey = preKey };
            }

            public E2ESession Bundle(bool includePreKey = true)
            {
                var creds = Auth.Creds;
                return new E2ESession
                {
                    RegistrationId = (uint)creds.RegistrationId,
                    IdentityKey = CryptoUtils.GenerateSignalPubKey(creds.SignedIdentityKey.Public),
                    SignedPreKey = new SignedPreKey
                    {
                        KeyId = creds.SignedPreKey.KeyId,
                        Public = CryptoUtils.GenerateSignalPubKey(creds.SignedPreKey.Public),
                        Signature = creds.SignedPreKey.Signature
                    },
                    PreKey = includePreKey ? new PreKeyPair { KeyId = PreKey.KeyId, Public = PreKey.Public } : null!
                };
            }
        }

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
            Assert.Throws<SessionError>(() => bobToAlice.DecryptWhisperMessage(tampered));

            var tamperedBody = (byte[])msg.Data.Clone();
            tamperedBody[tamperedBody.Length / 2] ^= 0x01;
            Assert.Catch(() => bobToAlice.DecryptWhisperMessage(tamperedBody));

            // The failed attempts must not have damaged the session: the genuine message still decrypts once.
            Assert.That(Text(bobToAlice.DecryptWhisperMessage(msg.Data)), Is.EqualTo("secret"));
            Assert.Throws<SessionError>(() => bobToAlice.DecryptWhisperMessage(msg.Data), "replay");
        }

        [Test]
        public void NoSession_ThrowsSessionError()
        {
            var alice = Party.Create();
            var cipher = new SessionCipher(alice.Storage, new ProtocolAddress(BobJid));
            Assert.Throws<SessionError>(() => cipher.DecryptWhisperMessage(new byte[40]));
            Assert.Throws<SessionError>(() => cipher.Encrypt(Bytes("x")));
        }

        [Test]
        public void InitOutgoing_RejectsBadSignedPreKeySignature()
        {
            var alice = Party.Create();
            var bob = Party.Create();
            var bundle = bob.Bundle();
            bundle.SignedPreKey.Signature = (byte[])bundle.SignedPreKey.Signature.Clone();
            bundle.SignedPreKey.Signature[10] ^= 0x01;
            Assert.Throws<SessionError>(() => new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoing(bundle));

            // Signed by a different identity key.
            var mallory = Party.Create();
            var forged = bob.Bundle();
            forged.IdentityKey = CryptoUtils.GenerateSignalPubKey(mallory.Auth.Creds.SignedIdentityKey.Public);
            Assert.Throws<SessionError>(() => new SessionBuilder(alice.Storage, new ProtocolAddress(BobJid)).InitOutGoing(forged));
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

        // ---------------------------------------------------------------- groups

        private static Message.Types.SenderKeyDistributionMessage Skdm(string group, byte[] serialized) => new()
        {
            GroupId = group,
            AxolotlSenderKeyDistributionMessage = ByteString.CopyFrom(serialized)
        };

        [Test]
        public void Group_SenderKeyRoundTrip_IncludingOutOfOrder()
        {
            var group = "120363000000000001@g.us";
            var aliceRepo = new SignalRepository(Party.Create().Auth);
            var bobRepo = new SignalRepository(Party.Create().Auth);

            var sent = new List<GroupCipherMessage>();
            for (var i = 0; i < 5; i++)
                sent.Add(aliceRepo.EncryptGroupMessage(group, AliceJid, Bytes($"g{i}")));

            bobRepo.ProcessSenderKeyDistributionMessage(AliceJid, Skdm(group, sent[0].SenderKeyDistributionMessage));

            foreach (var i in new[] { 0, 3, 1 })
                Assert.That(Text(bobRepo.DecryptGroupMessage(group, AliceJid, sent[i].CipherText)), Is.EqualTo($"g{i}"));

            // A repeated distribution message must not wipe the keys already stored for skipped messages.
            bobRepo.ProcessSenderKeyDistributionMessage(AliceJid, Skdm(group, sent[4].SenderKeyDistributionMessage));
            foreach (var i in new[] { 4, 2 })
                Assert.That(Text(bobRepo.DecryptGroupMessage(group, AliceJid, sent[i].CipherText)), Is.EqualTo($"g{i}"));

            // Replays are rejected.
            Assert.Throws<GroupCipherException>(() => bobRepo.DecryptGroupMessage(group, AliceJid, sent[2].CipherText));
        }

        [Test]
        public void Group_TamperedMessageIsRejected()
        {
            var group = "120363000000000002@g.us";
            var aliceRepo = new SignalRepository(Party.Create().Auth);
            var bobRepo = new SignalRepository(Party.Create().Auth);
            var m = aliceRepo.EncryptGroupMessage(group, AliceJid, Bytes("hi"));
            bobRepo.ProcessSenderKeyDistributionMessage(AliceJid, Skdm(group, m.SenderKeyDistributionMessage));
            var bad = (byte[])m.CipherText.Clone();
            bad[8] ^= 0x01;
            Assert.Throws<GroupCipherException>(() => bobRepo.DecryptGroupMessage(group, AliceJid, bad));
            Assert.That(Text(bobRepo.DecryptGroupMessage(group, AliceJid, m.CipherText)), Is.EqualTo("hi"));
        }

        [Test]
        public void Group_CreateUsesFreshRandomKeys()
        {
            // Regression: GroupSessionBuilder.Create used a hard-coded key id, chain seed and signing key.
            var a = new GroupSessionBuilder(Party.Create().Storage).Create("g@g.us::a.0");
            var b = new GroupSessionBuilder(Party.Create().Storage).Create("g@g.us::a.0");
            Assert.That(a.Id, Is.Not.EqualTo(b.Id));
            Assert.That(a.ChainKey, Is.Not.EqualTo(b.ChainKey));
            Assert.That(a.SigningKey, Is.Not.EqualTo(b.SigningKey));
            Assert.That(a.SigningKey.Length, Is.EqualTo(33));
            Assert.That(a.ChainKey.Length, Is.EqualTo(32));

            // And Create is stable for an existing record.
            var party = Party.Create();
            var builder = new GroupSessionBuilder(party.Storage);
            var first = builder.Create("g@g.us::b.0");
            var second = builder.Create("g@g.us::b.0");
            Assert.That(second.Id, Is.EqualTo(first.Id));
            Assert.That(second.SigningKey, Is.EqualTo(first.SigningKey));
        }

        [Test]
        public void Group_EncryptDoesNotSkipIterations()
        {
            var group = "120363000000000003@g.us";
            var party = Party.Create();
            var repo = new SignalRepository(party.Auth);
            for (var i = 0; i < 4; i++)
                repo.EncryptGroupMessage(group, AliceJid, Bytes("x"));
            var record = party.Auth.Keys.Get<SenderKeyRecord>($"{group}::27111111111.0")!;
            var state = record.GetLatestSenderKeyState()!;
            Assert.That(state.SenderChainKey.Iteration, Is.EqualTo(4u));
            Assert.That(state.SenderMessages, Is.Empty);
        }

        // ---------------------------------------------------------------- crypto

        private static byte[] Hex(string hex) => Convert.FromHexString(hex);

        [TestCase("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4",
                  "e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c",
                  "c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552")]
        [TestCase("4b66e9d4d1b4673c5ad22691957d6af5c11b6421e0ea01d42ca4169e7918ba0d",
                  "e5210f12786811d3f4b7959d0538ae2c31dbe7106fc03c3efc4cd549c715a493",
                  "95cbde9476e8907d7aade45cb4b873f88b595a68799fa152e6f8f7647aac7957")]
        public void X25519_Rfc7748_Section5_2(string scalar, string u, string expected)
        {
            Assert.That(Convert.ToHexString(Curve.CalculateAgreement(Hex(u), Hex(scalar))).ToLowerInvariant(), Is.EqualTo(expected));
            // Same with the 33-byte prefixed public key form.
            Assert.That(Convert.ToHexString(Curve.CalculateAgreement(Curve.PrefixKey(Hex(u)), Hex(scalar))).ToLowerInvariant(), Is.EqualTo(expected));
        }

        [Test]
        public void X25519_Rfc7748_Section6_1_DiffieHellman()
        {
            var aPriv = Hex("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
            var aPub = Hex("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a");
            var bPriv = Hex("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
            var bPub = Hex("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
            var shared = "4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742";
            Assert.That(Convert.ToHexString(Curve.CalculateAgreement(bPub, aPriv)).ToLowerInvariant(), Is.EqualTo(shared));
            Assert.That(Convert.ToHexString(Curve.CalculateAgreement(aPub, bPriv)).ToLowerInvariant(), Is.EqualTo(shared));
        }

        [Test]
        public void X25519_GeneratedKeysAgree()
        {
            for (var i = 0; i < 20; i++)
            {
                var a = Curve.GenerateKeyPair();
                var b = Curve.GenerateKeyPair();
                Assert.That(a.Public.Length, Is.EqualTo(33));
                Assert.That(a.Public[0], Is.EqualTo((byte)5));
                Assert.That(a.Private.Length, Is.EqualTo(32));
                Assert.That(Curve.CalculateAgreement(b.Public, a.Private), Is.EqualTo(Curve.CalculateAgreement(a.Public, b.Private)));
                // Cross-check against the independent BouncyCastle implementation.
                Assert.That(Curve.CalculateAgreement(b.Public, a.Private), Is.EqualTo(CryptoUtils.SharedKey(a.Private, b.Public.AsSpan(1).ToArray())));
            }
        }

        [Test]
        public void Signature_RoundTripAndTamperDetection()
        {
            var pair = Curve.GenerateKeyPair();
            var message = Bytes("the quick brown fox");
            var signature = Curve.CalculateSignature(pair.Private, message);
            Assert.That(signature.Length, Is.EqualTo(64));
            Assert.That(Curve.VerifySignature(pair.Public, message, signature), Is.True);
            Assert.That(Curve.VerifySignature(pair.Public.AsSpan(1).ToArray(), message, signature), Is.True, "bare 32-byte key");

            var badMessage = (byte[])message.Clone();
            badMessage[3] ^= 0x01;
            Assert.That(Curve.VerifySignature(pair.Public, badMessage, signature), Is.False);

            for (var bit = 0; bit < 64 * 8; bit += 13)
            {
                var badSig = (byte[])signature.Clone();
                badSig[bit / 8] ^= (byte)(1 << (bit % 8));
                Assert.That(Curve.VerifySignature(pair.Public, message, badSig), Is.False, $"flipped signature bit {bit}");
            }

            var other = Curve.GenerateKeyPair();
            Assert.That(Curve.VerifySignature(other.Public, message, signature), Is.False);
            Assert.That(Curve.VerifySignature(pair.Public, message, signature[..63]), Is.False, "short signature");
        }

        [Test]
        public void RegistrationId_Is14BitAndUsesBothBytes()
        {
            var seen = new HashSet<int>();
            for (var i = 0; i < 5000; i++)
            {
                var id = KeyHelper.GenerateRegistrationId();
                Assert.That(id, Is.InRange(1, 0x3fff));
                seen.Add(id);
            }
            Assert.That(seen.Max(), Is.GreaterThan(255), "ids above 8 bits must occur");
            Assert.That(seen.Count, Is.GreaterThan(1000));
        }
    }
}
