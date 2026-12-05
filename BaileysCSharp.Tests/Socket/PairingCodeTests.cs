using System.Text;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// Pairing-code login (Baileys socket.ts requestPairingCode, messages-recv.ts link_code_companion_reg, Utils/crypto.ts,
    /// Utils/companion-reg-client-utils.ts). Expected values were computed with Node's crypto (pbkdf2Sync, aes-256-ctr/gcm,
    /// diffieHellman x25519, hkdfSync) following the Baileys algorithm.
    /// </summary>
    public class PairingCodeTests
    {
        private static byte[] Hex(string hex) => Convert.FromHexString(hex);
        private static byte[] Fill(byte b, int n) => Enumerable.Repeat(b, n).ToArray();

        // fixed key material (private keys are repeated bytes, publics computed with Node)
        private static readonly byte[] IdPub = Hex("7b4e909bbe7ffe44c465a220037d608ee35897d31ef972f07f74892cb0f73f13");
        private static readonly byte[] EphPub = Hex("0faa684ed28867b97f4a6a2dee5df8ce974e76b7018e3f22a1c4cf2678570f20");
        private static readonly byte[] PrimEphPub = Hex("7b0d47d93427f8311160781c7c733fd89f88970aef490d8aa0ee19a4cb8a1b14");
        private static readonly byte[] PrimIdPub = Hex("ff2ee45601ec1b67310c7790404585ae697331eee1c1f8cf2419731c1fff3e6b");

        private static AuthenticationCreds Creds()
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.SignedIdentityKey = new KeyPair { Private = Fill(0x11, 32), Public = IdPub };
            creds.PairingEphemeralKeyPair = new KeyPair { Private = Fill(0x22, 32), Public = EphPub };
            creds.NoiseKey = new KeyPair { Private = Fill(0x0a, 32), Public = Fill(0x0b, 32) };
            creds.PairingCode = "ABCD1234";
            creds.Me = PairingCodeUtils.BuildPairingMe("27123456789");
            return creds;
        }

        /// <summary>Deterministic random source: serves the queued chunks in order.</summary>
        private static Func<int, byte[]> Sequence(params byte[][] chunks)
        {
            var queue = new Queue<byte[]>(chunks);
            return n =>
            {
                var chunk = queue.Dequeue();
                Assert.That(chunk, Has.Length.EqualTo(n), "unexpected random request size");
                return chunk;
            };
        }

        // ------------------------------------------------------------ code generation

        [TestCase(new byte[] { 0, 0, 0, 0, 0 }, "11111111")]
        [TestCase(new byte[] { 255, 255, 255, 255, 255 }, "ZZZZZZZZ")]
        [TestCase(new byte[] { 1, 2, 3, 4, 5 }, "15217216")]
        [TestCase(new byte[] { 0xde, 0xad, 0xbe, 0xef, 0x42 }, "VTPVXVT3")]
        [TestCase(new byte[] { 0x80, 0x40, 0x20, 0x10, 0x08 }, "H2131519")]
        [TestCase(new byte[] { 1, 2, 3 }, "15217")]
        public void BytesToCrockford_MatchesBaileys(byte[] input, string expected)
        {
            Assert.That(PairingCodeUtils.BytesToCrockford(input), Is.EqualTo(expected));
        }

        [Test]
        public void GeneratedCodes_Are8CharsFromTheCrockfordAlphabet()
        {
            Assert.That(PairingCodeUtils.CrockfordCharacters, Has.Length.EqualTo(32));
            Assert.That(PairingCodeUtils.CrockfordCharacters, Does.Not.Contain("0").And.Not.Contain("I").And.Not.Contain("O").And.Not.Contain("U"));
            for (var i = 0; i < 200; i++)
            {
                var code = PairingCodeUtils.GeneratePairingCode();
                Assert.That(code, Has.Length.EqualTo(8));
                Assert.That(code.All(c => PairingCodeUtils.CrockfordCharacters.Contains(c)), Is.True, code);
            }
            Assert.That(PairingCodeUtils.GeneratePairingCode(), Is.Not.EqualTo(PairingCodeUtils.GeneratePairingCode()));
        }

        [Test]
        public void CustomCode_MustBeExactlyEightChars()
        {
            Assert.DoesNotThrow(() => PairingCodeUtils.ValidateCustomPairingCode("ABCD1234"));
            Assert.DoesNotThrow(() => PairingCodeUtils.ValidateCustomPairingCode("abcdefgh"));
            Assert.Throws<ArgumentException>(() => PairingCodeUtils.ValidateCustomPairingCode("ABCD123"));
            Assert.Throws<ArgumentException>(() => PairingCodeUtils.ValidateCustomPairingCode("ABCD12345"));
            Assert.Throws<ArgumentException>(() => PairingCodeUtils.ValidateCustomPairingCode(""));
        }

        // ------------------------------------------------------------ crypto

        [Test]
        public void DerivePairingCodeKey_MatchesTheBaileysAlgorithm()
        {
            var key = PairingCodeUtils.DerivePairingCodeKey("ABCD1234", new byte[32]);
            Assert.That(Convert.ToHexString(key).ToLowerInvariant(), Is.EqualTo("7276bb91373faa30099d552168db69ab2dff233a17433da21edc43af2a77cedf"));
            Assert.That(PairingCodeUtils.Pbkdf2Iterations, Is.EqualTo(131072));
        }

        [Test]
        public void AesCtr_MatchesNistSp80038aAes256Vector()
        {
            var key = Hex("603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4");
            var counter = Hex("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff");
            var plain = Hex("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710");
            var expected = Hex("601ec313775789a5b7a7f504bbf3d228f443e3ca4d62b59aca84e990cacaf5c52b0930daa23de94ce87017ba2d84988ddfc9c58db67aada613c2dd08457941a6");

            Assert.That(PairingCodeUtils.AesCtr(plain, key, counter), Is.EqualTo(expected));
            Assert.That(PairingCodeUtils.AesCtr(expected, key, counter), Is.EqualTo(plain), "CTR decryption is the same operation");
        }

        [Test]
        public void AesCtr_CarriesTheCounterAcrossBytes_AndWrapsAround_LikeOpenSsl()
        {
            var key = Fill(0x01, 32);
            var zeros = new byte[48];
            Assert.That(PairingCodeUtils.AesCtr(zeros, key, Hex("00000000000000000000000000ffffff")),
                Is.EqualTo(Hex("2d29ebe147b64ee16347b48cb2bb4e7a0d7b75faa927a309ef0d21ea9fca33ea8cecbf5b8fda81efd6bd89825f0fb5f0")));
            Assert.That(PairingCodeUtils.AesCtr(zeros, key, Fill(0xff, 16)),
                Is.EqualTo(Hex("0c538d65095587c749d66bb2104e3ae37298caa565031eadc6ce23d23ea66378aea8ae8944b639cd082adec4fed32207")));
        }

        [Test]
        public void AesCtr_HandlesPartialBlocksAndEmptyInput()
        {
            var key = Fill(0x01, 32);
            var iv = Fill(0x02, 16);
            var full = PairingCodeUtils.AesCtr(new byte[40], key, iv);
            Assert.That(PairingCodeUtils.AesCtr(new byte[5], key, iv), Is.EqualTo(full[..5]));
            Assert.That(PairingCodeUtils.AesCtr(new byte[17], key, iv), Is.EqualTo(full[..17]));
            Assert.That(PairingCodeUtils.AesCtr([], key, iv), Is.Empty);
            Assert.Throws<ArgumentException>(() => PairingCodeUtils.AesCtr(new byte[4], new byte[16], iv));
            Assert.Throws<ArgumentException>(() => PairingCodeUtils.AesCtr(new byte[4], key, new byte[12]));
        }

        // ------------------------------------------------------------ companion platform

        [TestCase("Ubuntu", "Chrome", "1")]
        [TestCase("Mac OS", "Safari", "6")]
        [TestCase("Windows", "Edge", "2")]
        [TestCase("Ubuntu", "Firefox", "3")]
        [TestCase("Ubuntu", "Opera", "5")]
        [TestCase("Ubuntu", "IE", "4")]
        [TestCase("Windows", "Desktop", "8")]
        [TestCase("Mac OS", "Desktop", "7")]
        [TestCase("Ubuntu", "Brave", "9")]
        public void CompanionPlatformId_FollowsBaileys(string os, string browser, string expected)
        {
            Assert.That(PairingCodeUtils.GetCompanionPlatformId([os, browser, "1.0"]), Is.EqualTo(expected));
        }

        // ------------------------------------------------------------ companion_hello

        [Test]
        public void GeneratePairingKey_IsSaltIvAndCtrOfTheEphemeralPublicKey()
        {
            var payload = PairingCodeUtils.GeneratePairingKey(Creds(), Sequence(Fill(0x88, 32), Fill(0x99, 16)));

            Assert.That(Convert.ToHexString(payload).ToLowerInvariant(), Is.EqualTo(
                "88888888888888888888888888888888888888888888888888888888888888889999999999999999999999999999999938190f5662828a37690ff61899f08ad6d58d9b770fa84e453589c141db437b23"));
            Assert.That(payload, Has.Length.EqualTo(80));
        }

        [Test]
        public void CompanionHello_HasTheBaileysShape()
        {
            var creds = Creds();
            var node = PairingCodeUtils.BuildCompanionHello(creds, ["Ubuntu", "Chrome", "20.0.04"], "TAG.1-5", Sequence(Fill(0x88, 32), Fill(0x99, 16)));

            Assert.That(node.tag, Is.EqualTo("iq"));
            Assert.That(node.attrs, Is.EqualTo(new Dictionary<string, string> { ["to"] = "@s.whatsapp.net", ["type"] = "set", ["id"] = "TAG.1-5", ["xmlns"] = "md" }));
            var reg = GetBinaryNodeChild(node, "link_code_companion_reg")!;
            Assert.That(reg.attrs, Is.EqualTo(new Dictionary<string, string>
            {
                ["jid"] = "27123456789@s.whatsapp.net",
                ["stage"] = "companion_hello",
                ["should_show_push_notification"] = "true",
            }));
            Assert.That(GetAllBinaryNodeChildren(reg).Select(c => c.tag), Is.EqualTo(new[]
            {
                "link_code_pairing_wrapped_companion_ephemeral_pub", "companion_server_auth_key_pub", "companion_platform_id",
                "companion_platform_display", "link_code_pairing_nonce",
            }));
            Assert.That(GetBinaryNodeChildBuffer(reg, "link_code_pairing_wrapped_companion_ephemeral_pub"), Has.Length.EqualTo(80));
            Assert.That(GetBinaryNodeChildBuffer(reg, "companion_server_auth_key_pub"), Is.EqualTo(creds.NoiseKey.Public));
            Assert.That(GetBinaryNodeChild(reg, "companion_platform_id")!.content, Is.EqualTo("1"));
            Assert.That(GetBinaryNodeChild(reg, "companion_platform_display")!.content, Is.EqualTo("Chrome (Ubuntu)"));
            Assert.That(GetBinaryNodeChild(reg, "link_code_pairing_nonce")!.content, Is.EqualTo("0"));
            Assert.DoesNotThrow(() => BufferWriter.EncodeBinaryNode(node), "the node must be encodable");
        }

        [Test]
        public void PairingMe_IsThePhoneNumberJidWithTheTildeName()
        {
            var me = PairingCodeUtils.BuildPairingMe("27123456789");
            Assert.That(me.ID, Is.EqualTo("27123456789@s.whatsapp.net"));
            Assert.That(me.Name, Is.EqualTo("~"));
        }

        // ------------------------------------------------------------ companion_finish

        private static BinaryNode Notification(byte[] wrapped, byte[]? primaryIdentity = null, byte[]? pairingRef = null)
        {
            var reg = new BinaryNode("link_code_companion_reg")
            {
                content = new[]
                {
                    new BinaryNode("link_code_pairing_ref", pairingRef ?? Encoding.UTF8.GetBytes("REF-1")),
                    new BinaryNode("primary_identity_pub", primaryIdentity ?? PrimIdPub),
                    new BinaryNode("link_code_pairing_wrapped_primary_ephemeral_pub", wrapped),
                },
            };
            return new BinaryNode("notification") { attrs = { ["type"] = "link_code_companion_reg", ["from"] = "@s.whatsapp.net" }, content = new[] { reg } };
        }

        private static readonly byte[] WrappedPrimary = Hex(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaabbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbe8864dcca2fd3bd7108f5f67ebedbcf1888fe5aa9811d4b405a78c2a6792413a");

        [Test]
        public void DecipherLinkPublicKey_UnwrapsThePrimaryEphemeralKey()
        {
            Assert.That(PairingCodeUtils.DecipherLinkPublicKey("ABCD1234", WrappedPrimary), Is.EqualTo(PrimEphPub));
            Assert.That(PairingCodeUtils.DecipherLinkPublicKey("WRONG123", WrappedPrimary), Is.Not.EqualTo(PrimEphPub));
        }

        [Test]
        public void DecipherLinkPublicKey_RejectsAShortPayload()
        {
            Assert.Throws<BaileysCSharp.Core.Exceptions.Boom>(() => PairingCodeUtils.DecipherLinkPublicKey("ABCD1234", new byte[79]));
        }

        [Test]
        public void CompanionFinish_MatchesTheBaileysKeyBundleAndAdvSecret()
        {
            var creds = Creds();
            var finish = PairingCodeUtils.BuildCompanionFinish(creds, Notification(WrappedPrimary), "TAG.2-1",
                Sequence(Fill(0x55, 32), Fill(0x66, 32), Fill(0x77, 12)));

            Assert.That(finish.AdvSecretKey, Is.EqualTo("zQSO5CsjXXiqKQPUx4+XURWm7Zu5ImdZnv7STPop+OM="));

            var stanza = finish.Stanza;
            Assert.That(stanza.tag, Is.EqualTo("iq"));
            Assert.That(stanza.attrs, Is.EqualTo(new Dictionary<string, string> { ["to"] = "@s.whatsapp.net", ["type"] = "set", ["id"] = "TAG.2-1", ["xmlns"] = "md" }));
            var reg = GetBinaryNodeChild(stanza, "link_code_companion_reg")!;
            Assert.That(reg.attrs, Is.EqualTo(new Dictionary<string, string> { ["jid"] = "27123456789@s.whatsapp.net", ["stage"] = "companion_finish" }));
            Assert.That(GetAllBinaryNodeChildren(reg).Select(c => c.tag), Is.EqualTo(new[]
            {
                "link_code_pairing_wrapped_key_bundle", "companion_identity_public", "link_code_pairing_ref",
            }));
            Assert.That(Convert.ToHexString(GetBinaryNodeChildBuffer(reg, "link_code_pairing_wrapped_key_bundle")!).ToLowerInvariant(), Is.EqualTo(
                "6666666666666666666666666666666666666666666666666666666666666666777777777777777777777777ae976b5a0a05979bab1e64dcba6b3fe62314dcbaa547f2328b1b88646b457a05a30e35db3c334fc3d9ff514829ca42189fd05fbb80189c641860a798247f263f5551b1229cdb3090c606d9ed9592adae65d36de6e0a50a1bb8bbc83dbb88a47569af6a655761eb9eb2713a69007a53eb"));
            Assert.That(GetBinaryNodeChildBuffer(reg, "companion_identity_public"), Is.EqualTo(IdPub));
            Assert.That(Encoding.UTF8.GetString(GetBinaryNodeChildBuffer(reg, "link_code_pairing_ref")!), Is.EqualTo("REF-1"));
            Assert.DoesNotThrow(() => BufferWriter.EncodeBinaryNode(stanza));
        }

        [Test]
        public void CompanionFinish_DoesNotTouchTheCreds()
        {
            var creds = Creds();
            var adv = creds.AdvSecretKey;
            PairingCodeUtils.BuildCompanionFinish(creds, Notification(WrappedPrimary), "T");
            Assert.That(creds.AdvSecretKey, Is.EqualTo(adv));
            Assert.That(creds.Registered, Is.False);
        }

        [Test]
        public void CompanionFinish_FailsWithoutAPairingCodeOrWithMissingChildren()
        {
            var creds = Creds();
            creds.PairingCode = null;
            Assert.Throws<BaileysCSharp.Core.Exceptions.Boom>(() => PairingCodeUtils.BuildCompanionFinish(creds, Notification(WrappedPrimary), "T"));

            creds = Creds();
            var incomplete = new BinaryNode("notification") { content = new[] { new BinaryNode("link_code_companion_reg") { content = new[] { new BinaryNode("link_code_pairing_ref", new byte[] { 1 }) } } } };
            Assert.Throws<BaileysCSharp.Core.Exceptions.Boom>(() => PairingCodeUtils.BuildCompanionFinish(creds, incomplete, "T"));
            Assert.Throws<BaileysCSharp.Core.Exceptions.Boom>(() => PairingCodeUtils.BuildCompanionFinish(creds, new BinaryNode("notification"), "T"));
        }

        // ------------------------------------------------------------ creds persistence

        [Test]
        public void Creds_RoundTripPairingFields()
        {
            var creds = Creds();
            creds.Registered = true;

            var restored = AuthenticationCreds.Deserialize(AuthenticationCreds.Serialize(creds))!;

            Assert.That(restored.PairingCode, Is.EqualTo("ABCD1234"));
            Assert.That(restored.PairingEphemeralKeyPair.Private, Is.EqualTo(creds.PairingEphemeralKeyPair.Private));
            Assert.That(restored.PairingEphemeralKeyPair.Public, Is.EqualTo(EphPub));
            Assert.That(restored.Me.ID, Is.EqualTo("27123456789@s.whatsapp.net"));
            Assert.That(restored.Me.Name, Is.EqualTo("~"));
            Assert.That(restored.AdvSecretKey, Is.EqualTo(creds.AdvSecretKey));
            Assert.That(restored.Registered, Is.True);
        }

        [Test]
        public void Creds_WrittenWithoutAPairingCode_StayReadable()
        {
            // a fresh creds file (no pairing requested) has no pairingCode, and files written before it existed lack the property altogether
            var fresh = AuthenticationCreds.Deserialize(AuthenticationCreds.Serialize(AuthenticationUtils.InitAuthCreds()))!;
            Assert.That(fresh.PairingCode, Is.Null);
            Assert.That(fresh.PairingEphemeralKeyPair.Public, Has.Length.EqualTo(32));

            var old = AuthenticationCreds.Deserialize("{\"registrationId\": 7, \"advSecretKey\": \"AAAA\"}")!;
            Assert.That(old.PairingCode, Is.Null);
            Assert.That(old.PairingEphemeralKeyPair, Is.Null);
            Assert.That(old.RegistrationId, Is.EqualTo(7));

            using var fx = TestFixtures.Copy("Signal/CreateSession");
            var fixture = AuthenticationCreds.Deserialize(File.ReadAllText(fx.PathTo("creds.json")))!;
            Assert.That(fixture.PairingCode, Is.Null);
            Assert.That(fixture.Me.ID, Is.EqualTo("27665245067:83@s.whatsapp.net"));
        }
    }
}
