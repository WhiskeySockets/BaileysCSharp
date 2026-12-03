using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using Textsecure;

namespace BaileysCSharp.Tests.Signal
{
    /// <summary>
    /// Signal tests driven by captured real-world state (Baileys-JS creds + libsignal session files).
    /// Every test works on a private temp copy of its fixture set (converted from the legacy layout on open).
    /// All injected randomness comes from <see cref="ScriptedKeySource"/>, so ciphertexts are exact.
    /// </summary>
    public class SignalFixtureTests
    {
        private static async Task<(SignalStorage storage, AuthenticationState auth)> Open(TestFixtures fx)
        {
            // the fixtures are in the legacy layout; opening converts the temp copy
            var state = await MultiFileAuthState.OpenAsync(fx.Root);
            return (new SignalStorage(state.State), state.State);
        }

        [Test]
        public async Task DecryptPreKeyWhisperMessage_FromCapturedMessage_DerivesExpectedChainKey()
        {
            using var fx = TestFixtures.Copy("Signal/CreateSession");
            var (storage, _) = await Open(fx);

            // Incoming pre-key message: the only fresh key generated is the first ratchet key.
            storage.KeySource = new ScriptedKeySource().WithKeyPair(new KeyPair
            {
                Private = Convert.FromBase64String("YMo0xElvzL4B8sUM4wysBbiVy3CcDRPvRtB2470+Amc="),
                Public = Convert.FromBase64String("Bai5PQJsxdIDXWRLAIm8FFe4EPp8jOInm/ElXUhKSRYf")
            });

            var data = Convert.FromBase64String("MwgHEiEF51qjnXcsRw0BrXzGAYZ8VCpxFV+1Szg483wTzJVoWlAaIQWBMy0fikSwDpotqPycui0iPIt0yeJAScZlVKprz+uORSJSMwohBW5Ysg2vPDJVNeNjB3jbtnDAjZCnHatgNnPGsa2XOoIWEAAYACIg63vX5iFT/NLxuC/qdyDWp/KjS8zbemqvTogJoWbzn/EFuDqf2goX2Sjz3pTzBDAB");
            var cipher = new SessionCipher(storage, new ProtocolAddress("27665245067@whatsapp.net"));
            var plaintext = await cipher.DecryptPreKeyWhisperMessageAsync(data);
            Assert.That(plaintext, Is.Not.Empty);

            var preKeyProto = PreKeyWhisperMessage.Parser.ParseFrom(data.Slice(1));
            var session = (await cipher.GetRecordAsync())!.GetSession(preKeyProto.BaseKey.ToBase64())!;

            // Regression snapshot: value produced by the Baileys-JS capture this fixture came from.
            Assert.That(session.Chains["BW5Ysg2vPDJVNeNjB3jbtnDAjZCnHatgNnPGsa2XOoIW"].ChainKey!.Key.ToBase64(),
                Is.EqualTo("Ta+oOkXWh4uB53EkiuOy2VTgG9M5k6sDVVnKhOAzRtA="));
        }

        [Test]
        public async Task Encrypt_OnCapturedSession_ProducesExpectedCiphertextAndAdvancesChain()
        {
            using var fx = TestFixtures.Copy("Signal/OneToOne");
            var (storage, _) = await Open(fx);
            var cipher = new SessionCipher(storage, new ProtocolAddress("27797798179@whatsapp.net"));
            var data = Convert.FromBase64String("+gEwChoyNzc5Nzc5ODE3OUBzLndoYXRzYXBwLm5ldBISMhAKDm9oIGhlbGxvIHRoZXJlAwMD");

            var first = await cipher.EncryptAsync(data);
            Assert.That(first.Data.ToBase64(), Is.EqualTo("MwohBZTF9+2FCJ5gK4GVpWGbfsHorSV+Ak5kjXBwol/k3Z1HEAAYACJAXTAtgSv9hL3PuFlqCQX2t4dV9S59gKGnVE3CBzod/6sLf3zM9dd3Z2cJh83rqKUGGkoNa5Q6jSqTxyIzanp63IU0ZCFnNqSf"));

            await cipher.EncryptAsync(data);
            var session = (await cipher.GetRecordAsync())!.Sessions["BfVT0Dram/Xpa5pBIzH+LbTB3kfro7Y4x3+uhQEIS2sv"];
            var chain = session.Chains[session.CurrentRatchet.EphemeralKeyPair.Public.ToBase64()];
            Assert.That(chain.ChainKey!.Key.ToBase64(), Is.EqualTo("1d4d9xbnPgaXS4tckvJNyQ2ijGytNWEUxjoDDkHNHNo="));
        }

        [Test]
        public async Task Encrypt_IsRepeatableAcrossIndependentCopies()
        {
            // Regression for the old flaky test: state lives in a per-test temp copy, never in bin/.
            for (var run = 0; run < 3; run++)
            {
                using var fx = TestFixtures.Copy("Signal/OneToOne");
                var (storage, _) = await Open(fx);
                var cipher = new SessionCipher(storage, new ProtocolAddress("27797798179@whatsapp.net"));
                var enc = await cipher.EncryptAsync(Convert.FromBase64String("+gEwChoyNzc5Nzc5ODE3OUBzLndoYXRzYXBwLm5ldBISMhAKDm9oIGhlbGxvIHRoZXJlAwMD"));
                Assert.That(enc.Data.ToBase64(), Is.EqualTo("MwohBZTF9+2FCJ5gK4GVpWGbfsHorSV+Ak5kjXBwol/k3Z1HEAAYACJAXTAtgSv9hL3PuFlqCQX2t4dV9S59gKGnVE3CBzod/6sLf3zM9dd3Z2cJh83rqKUGGkoNa5Q6jSqTxyIzanp63IU0ZCFnNqSf"), $"run {run}");
            }
        }

        [Test]
        public async Task LegacySessionFiles_AreConvertedInTheTempCopyOnly()
        {
            using var fx = TestFixtures.Copy("Signal/OneToOne");
            var (storage, _) = await Open(fx);
            await new SessionCipher(storage, new ProtocolAddress("27797798179@whatsapp.net")).GetRecordAsync();

            Assert.That(File.Exists(fx.PathTo("session-27797798179.0.json")), Is.True, "converted to the flat layout in the copy");
            Assert.That(Directory.Exists(fx.PathTo("session")), Is.False);
            var original = Path.Combine(TestFixtures.DataRoot, "Signal", "OneToOne", "session", "session-27797798179.0.json");
            Assert.That(File.Exists(original), Is.True, "the shipped fixture is untouched");
        }

        [Test]
        public async Task InitOutgoing_FromCapturedBundle_RecordsExpectedBaseKey()
        {
            using var fx = TestFixtures.Copy("Signal/OneToOne");
            var (storage, _) = await Open(fx);

            var lines = @"Outgoing: 27797798179.17
Be2bRNKMspaCBZbebXcfsFthN07kj3FlvOns/dyHNcFz
BSxNNMB0nIVraSvQ3+00o8Aw6qNJfvp3McNE3rZmb40Q
16591268
1
BXMo39+yxfO9uF6IHoWczHHgqKZ3fkNtnEvLIOmrcrEU
hIN7l2sU/djZWGCp1yb64mfm+kj8HlW4f9qn0af9SAOgoyV51yuQVtmfRigQIZklNVGe0Mp6gwl6oE8K+i5WAg==
BWIb5rB+tzjVPfwoUvJyWTcqyUAoU067jAdgpQRMuXxv
kFQ3siF82p1LwzGBxmAbVINNv4fXlItxU1mmH82061s=
BdWUmSafT6S+K2DBIuc/COjncHSoXm2vyKgJg/UTeThc
COLzV1PCiQLEfrcdUyGq6LBhU8AH8vFElHMyFLm5In4=
Outgoing: 27797798179.17 done".Replace("\r", "");
            var split = lines.Split('\n');

            var bundle = new E2ESession
            {
                IdentityKey = Convert.FromBase64String(split[1]),
                PreKey = new PreKeyPair { Public = Convert.FromBase64String(split[2]), KeyId = split[3].ToUInt32() },
                RegistrationId = 569050546,
                SignedPreKey = new SignedPreKey
                {
                    KeyId = split[4].ToUInt32(),
                    Public = Convert.FromBase64String(split[5]),
                    Signature = Convert.FromBase64String(split[6])
                },
            };
            var baseKey = new KeyPair { Public = Convert.FromBase64String(split[7]), Private = Convert.FromBase64String(split[8]) };
            var outKey = new KeyPair { Public = Convert.FromBase64String(split[9]), Private = Convert.FromBase64String(split[10]) };

            // InitOutGoing asks for the base key first, then the first ratchet key.
            storage.KeySource = new ScriptedKeySource().WithKeyPair(baseKey).WithKeyPair(outKey);
            var record = await new SessionBuilder(storage, new ProtocolAddress("27797798179.17@whatsapp.net")).InitOutGoingAsync(bundle);

            var session = record.Sessions["BWIb5rB+tzjVPfwoUvJyWTcqyUAoU067jAdgpQRMuXxv"];
            Assert.That(session.PendingPreKey?.BaseKey?.ToBase64(), Is.EqualTo("BWIb5rB+tzjVPfwoUvJyWTcqyUAoU067jAdgpQRMuXxv"));
            Assert.That(session.CurrentRatchet.EphemeralKeyPair.Public, Is.EqualTo(outKey.Public));
        }

        [Test]
        public async Task GroupEncrypt_WithInjectedSenderKey_ProducesExpectedSkmsgAndDistributionMessage()
        {
            using var fx = TestFixtures.Copy("Signal/GroupEnc");
            var (_, auth) = await Open(fx);

            // The group sender key (id, chain seed, signing key) is injected so the expected ciphertext is fixed.
            var repository = new SignalRepository(auth, new ScriptedKeySource()
                .WithSenderKeyId(1228456509)
                .WithSenderKey(Convert.FromBase64String("mOsB3jVwAzTOjq08DpXJpWM4La6IvqyLSTpzSeZQjGo="))
                .WithKeyPair(new KeyPair
                {
                    Public = Convert.FromBase64String("BetS2PNKwvg7xDFgSg62k0kZFsq3QGb9Fx60+ikazut6"),
                    Private = Convert.FromBase64String("UA/qH1oY2WOmrLN13nfvXvzpybe4FByP5znZ1AQeM2M=")
                }));

            var result = await repository.EncryptGroupMessageAsync("120363264521029662@g.us", "27665245067:91@s.whatsapp.net",
                Convert.FromBase64String("MgcKBUhlbGxvBAQEBA=="));

            Assert.That(result.SenderKeyDistributionMessage.ToBase64(), Is.EqualTo("Mwi9hOPJBBAAGiCY6wHeNXADNM6OrTwOlcmlYzgtroi+rItJOnNJ5lCMaiIhBetS2PNKwvg7xDFgSg62k0kZFsq3QGb9Fx60+ikazut6"));
            Assert.That(result.CipherText.ToBase64(), Is.EqualTo("Mwi9hOPJBBAAGhA2p8UGDXCGJSU/Sf4mrx0jzn9FAB/Ko3IUyebmAYVh8livG2lfReUgS8eLzxvwDpJuPDwOWz1XRea8V+AzrdrOqNii+wNdfF+SUMFq9CDEiA=="));

            // The sender-key record is persisted in the temp copy.
            Assert.That(Directory.GetFiles(fx.Root, "sender-key-*.json"), Has.Length.EqualTo(1));
        }
    }
}
