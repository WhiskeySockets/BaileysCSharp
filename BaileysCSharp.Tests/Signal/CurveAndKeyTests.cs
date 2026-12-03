using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using Google.Protobuf;
using Proto;

namespace BaileysCSharp.Tests.Signal
{
    /// <summary>Curve25519 / XEdDSA / key helper primitives (RFC 7748 vectors).</summary>
    public class CurveAndKeyTests
    {
        private static byte[] Bytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);
        private static string Text(byte[] data) => System.Text.Encoding.UTF8.GetString(data);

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
