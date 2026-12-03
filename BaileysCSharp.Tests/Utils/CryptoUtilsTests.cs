using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using System.Security.Cryptography;
using LibHkdf = BaileysCSharp.Core.Utils.HKDF;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Hash / MAC / KDF / AES primitives checked against published vectors (RFC 5869, RFC 4231, NIST).</summary>
    public class CryptoUtilsTests
    {
        // ---------------------------------------------------------------- HKDF (RFC 5869, appendix A)

        private static readonly byte[] Tc1Ikm = Enumerable.Repeat((byte)0x0b, 22).ToArray();
        private static readonly byte[] Tc1Salt = Enumerable.Range(0x00, 0x0d).Select(i => (byte)i).ToArray();
        private static readonly byte[] Tc1Info = Enumerable.Range(0xf0, 10).Select(i => (byte)i).ToArray();
        private const string Tc1Prk = "077709362c2e32df0ddc3f0dc47bba6390b6c73bb50f9c3122ec844ad7c2b3e5";
        private const string Tc1Okm = "3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865";

        [Test]
        public void Hkdf_Rfc5869_TestCase1()
        {
            Assert.That(ToHex(CryptoUtils.HKDF(Tc1Ikm, 42, Tc1Salt, Tc1Info)), Is.EqualTo(Tc1Okm));
        }

        [Test]
        public void Hkdf_Rfc5869_TestCase3_EmptySaltAndInfo()
        {
            var ikm = Enumerable.Repeat((byte)0x0b, 22).ToArray();
            Assert.That(ToHex(CryptoUtils.HKDF(ikm, 42, [], [])),
                Is.EqualTo("8da4e775a563c18f715f802a063c5a31b8a11f5c5ee1879ec3454e5f3c738d2d9d201395faa4b61a96c8"));
        }

        [Test]
        public void HkdfClass_ExtractAndExpand_Rfc5869_TestCase1()
        {
            var prk = LibHkdf.Extract(Tc1Salt, Tc1Ikm);
            Assert.That(ToHex(prk), Is.EqualTo(Tc1Prk));
            Assert.That(ToHex(LibHkdf.Expand(prk, Tc1Info, 42)[..42]), Is.EqualTo(Tc1Okm));
        }

        [TestCase(32)]
        [TestCase(64)]
        [TestCase(112)]
        [TestCase(128)]
        public void Hkdf_AgreesWithDotNetImplementation(int length)
        {
            var ikm = Pattern(40, 1);
            var salt = Pattern(32, 2);
            var info = Utf8("some info");
            Assert.That(CryptoUtils.HKDF(ikm, length, salt, info),
                Is.EqualTo(System.Security.Cryptography.HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, length, salt, info)));
        }

        [Test]
        public void DeriveSecrets_EqualsHkdfExpansion()
        {
            // libsignal's deriveSecrets is HKDF with 32-byte chunks.
            var ikm = Pattern(32, 3);
            var salt = Pattern(32, 4);
            var info = Utf8("WhisperRatchet");

            var chunks = CryptoUtils.DeriveSecrets(ikm, salt, info, 3);
            Assert.That(chunks, Has.Length.EqualTo(3));
            Assert.That(chunks.SelectMany(c => c).ToArray(), Is.EqualTo(CryptoUtils.HKDF(ikm, 96, salt, info)));
            Assert.That(CryptoUtils.DeriveSecrets(ikm, salt, info, 2).SelectMany(c => c).ToArray(),
                Is.EqualTo(CryptoUtils.HKDF(ikm, 64, salt, info)));
        }

        // ---------------------------------------------------------------- hashes and MACs

        [Test]
        public void Sha256_Abc()
        {
            Assert.That(ToHex(CryptoUtils.Sha256(Utf8("abc"))), Is.EqualTo("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));
            Assert.That(ToHex(CryptoUtils.Sha256(Array.Empty<byte>())), Is.EqualTo("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"));
        }

        [Test]
        public void Md5_Abc()
        {
            Assert.That(ToHex(CryptoUtils.Md5("abc")), Is.EqualTo("900150983cd24fb0d6963f7d28e17f72"));
        }

        [Test]
        public void HmacSha256_Rfc4231_TestCase1()
        {
            var key = Enumerable.Repeat((byte)0x0b, 20).ToArray();
            Assert.That(ToHex(CryptoUtils.HmacSign(Utf8("Hi There"), key)),
                Is.EqualTo("b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7"));
            Assert.That(ToHex(CryptoUtils.CalculateMAC(key, Utf8("Hi There"))),
                Is.EqualTo("b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7"));
        }

        [Test]
        public void HmacSha512_Rfc4231_TestCase1()
        {
            var key = Enumerable.Repeat((byte)0x0b, 20).ToArray();
            Assert.That(ToHex(CryptoUtils.CalculateMAC(key, Utf8("Hi There"), "sha512")),
                Is.EqualTo("87aa7cdea5ef619d4ff0b4241a1d6cb02379f4e2ce4ec2787ad0b30545e17cdedaa833b7d6b8a702038b274eaea3f4e4be9d914eeb61f1702e696c203a126854"));
        }

        [Test]
        public void VerifyMac_AcceptsTruncatedMacAndRejectsTampering()
        {
            var key = Pattern(32, 1);
            var data = Utf8("payload");
            var mac = CryptoUtils.CalculateMAC(key, data)[..8];

            Assert.That(CryptoUtils.VerifyMac(data, key, mac, 8), Is.True);
            Assert.That(CryptoUtils.VerifyMac(Utf8("payloae"), key, mac, 8), Is.False);
            var flipped = (byte[])mac.Clone();
            flipped[0] ^= 1;
            Assert.That(CryptoUtils.VerifyMac(data, key, flipped, 8), Is.False);
            Assert.That(CryptoUtils.VerifyMac(data, key, mac[..7], 8), Is.False, "wrong MAC length");
        }

        // ---------------------------------------------------------------- AES

        [Test]
        public void AesGcm_NistTestCases()
        {
            var key = new byte[16];
            var iv = new byte[12];
            // NIST GCM test case 1 (empty plaintext): tag only
            Assert.That(ToHex(CryptoUtils.EncryptAESGCM([], key, iv, [])), Is.EqualTo("58e2fccefa7e3061367f1d57a4e7455a"));
            // test case 2: 16 zero bytes
            Assert.That(ToHex(CryptoUtils.EncryptAESGCM(new byte[16], key, iv, [])),
                Is.EqualTo("0388dace60b6a392f328c2b971b2fe78" + "ab6e47d42cec13bdf53a67b21257bddf"));
        }

        [Test]
        public void AesGcm_RoundTripWithAssociatedData_AndTamperDetection()
        {
            var key = Pattern(32, 1);
            var iv = Pattern(12, 2);
            var aad = Pattern(32, 3);
            var plaintext = Pattern(1000, 4);

            var sealedData = CryptoUtils.EncryptAESGCM(plaintext, key, iv, aad);
            Assert.That(sealedData, Has.Length.EqualTo(1016));
            Assert.That(CryptoUtils.DecryptAESGCM(sealedData, key, iv, aad), Is.EqualTo(plaintext));

            Assert.That(() => { CryptoUtils.DecryptAESGCM(sealedData, key, iv, Pattern(32, 9)); }, Throws.TypeOf<AuthenticationTagMismatchException>(), "wrong AAD");
            var flipped = (byte[])sealedData.Clone();
            flipped[10] ^= 1;
            Assert.That(() => { CryptoUtils.DecryptAESGCM(flipped, key, iv, aad); }, Throws.TypeOf<AuthenticationTagMismatchException>(), "tampered ciphertext");
        }

        [Test]
        public void AesCbc_Nist_Sp800_38a_F25_FirstBlock()
        {
            var key = Hex("603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4");
            var iv = Hex("000102030405060708090a0b0c0d0e0f");
            var plaintext = Hex("6bc1bee22e409f96e93d7e117393172a");

            var encrypted = CryptoUtils.EncryptAesCbcWithIV(plaintext, key, iv);
            Assert.That(ToHex(encrypted[..16]), Is.EqualTo("f58c4c04d6e5f1ba779eabfb5f7bfbd6"));
            Assert.That(encrypted, Has.Length.EqualTo(32), "PKCS7 padding adds a block");
            Assert.That(CryptoUtils.DecryptAesCbcWithIV(encrypted, key, iv), Is.EqualTo(plaintext));
        }

        [Test]
        public void AesCbc_IvPrefixedHelper_RoundTrips()
        {
            var key = Pattern(32, 1);
            var iv = Pattern(16, 2);
            var plaintext = Pattern(333, 3);
            var wire = iv.Concat(CryptoUtils.EncryptAesCbc(plaintext, key, iv)).ToArray();
            Assert.That(CryptoUtils.DecryptAesCbc(wire, key), Is.EqualTo(plaintext));
        }

        // ---------------------------------------------------------------- key pairs

        [Test]
        public void GenerateKeyPair_Has32ByteKeysAndAgrees()
        {
            var a = CryptoUtils.GenerateKeyPair();
            var b = CryptoUtils.GenerateKeyPair();
            Assert.That(a.Public, Has.Length.EqualTo(32));
            Assert.That(a.Private, Has.Length.EqualTo(32));
            Assert.That(a.Public, Is.Not.EqualTo(b.Public));
            Assert.That(CryptoUtils.SharedKey(a.Private, b.Public), Is.EqualTo(CryptoUtils.SharedKey(b.Private, a.Public)));
            Assert.That(CryptoUtils.GenerateSignalPubKey(a.Public), Is.EqualTo(new byte[] { 5 }.Concat(a.Public).ToArray()));
        }

        [Test]
        public void SharedKey_Rfc7748_Section6_1()
        {
            var aPriv = Hex("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
            var bPub = Hex("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
            Assert.That(ToHex(CryptoUtils.SharedKey(aPriv, bPub)), Is.EqualTo("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742"));
        }
    }
}
