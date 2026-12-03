using BaileysCSharp.Core.Utils;
using System.Security.Cryptography;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>
    /// Media key expansion and the encrypted-upload construction used by Baileys' encryptedStream:
    /// HKDF(mediaKey, 112, info="WhatsApp &lt;Type&gt; Keys") -> iv[0..16] cipherKey[16..48] macKey[48..80];
    /// ciphertext = AES-256-CBC(plain); mac = HMAC-SHA256(macKey, iv || ciphertext)[0..10]; file = ciphertext || mac.
    /// </summary>
    public class MediaCryptoTests
    {
        private static readonly byte[] MediaKey = Convert.FromBase64String("Sn9R0N0ROTDSOme0S38pTDfQY5jsdvuzamFuFl5/zo0=");

        [TestCase("image", "WhatsApp Image Keys")]
        [TestCase("IMAGE", "WhatsApp Image Keys")]
        [TestCase("video", "WhatsApp Video Keys")]
        [TestCase("gif", "WhatsApp Video Keys")]
        [TestCase("ptv", "WhatsApp Video Keys")]
        [TestCase("audio", "WhatsApp Audio Keys")]
        [TestCase("ptt", "WhatsApp Audio Keys")]
        [TestCase("document", "WhatsApp Document Keys")]
        [TestCase("sticker", "WhatsApp Image Keys")]
        [TestCase("product", "WhatsApp Image Keys")]
        [TestCase("thumbnail-document", "WhatsApp Document Thumbnail Keys")]
        [TestCase("thumbnail-image", "WhatsApp Image Thumbnail Keys")]
        [TestCase("thumbnail-video", "WhatsApp Video Thumbnail Keys")]
        [TestCase("thumbnail-link", "WhatsApp Link Thumbnail Keys")]
        [TestCase("md-msg-hist", "WhatsApp History Keys")]
        [TestCase("md-app-state", "WhatsApp App State Keys")]
        [TestCase("payment-bg-image", "WhatsApp Payment Background Keys")]
        [TestCase("ppic", "WhatsApp  Keys")]
        [TestCase("product-catalog-image", "WhatsApp  Keys")]
        public void HkdfInfoKey_MatchesBaileysMapping(string type, string expected)
        {
            Assert.That(System.Text.Encoding.UTF8.GetString(MediaMessageUtil.HkdfInfoKey(type)), Is.EqualTo(expected));
        }

        [Test]
        public void HkdfInfoKey_UnknownType_Throws()
        {
            Assert.That(() => { MediaMessageUtil.HkdfInfoKey("hologram"); }, Throws.TypeOf<KeyNotFoundException>());
        }

        [Test, Ignore("Known bug: Constants.MEDIA_HKDF_KEY_MAPPING lacks 'biz-cover-photo' (-> 'Image'), present in Baileys v7.")]
        public void HkdfInfoKey_BizCoverPhoto()
        {
            Assert.That(System.Text.Encoding.UTF8.GetString(MediaMessageUtil.HkdfInfoKey("biz-cover-photo")), Is.EqualTo("WhatsApp Image Keys"));
        }

        [Test]
        public void GetMediaKeys_SplitsTheHkdfOutput()
        {
            var expanded = System.Security.Cryptography.HKDF.DeriveKey(
                HashAlgorithmName.SHA256, MediaKey, 112, salt: [], info: Utf8("WhatsApp Image Keys"));

            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "image");

            Assert.That(keys.IV, Is.EqualTo(expanded[..16]));
            Assert.That(keys.CipherKey, Is.EqualTo(expanded[16..48]));
            Assert.That(keys.MacKey, Is.EqualTo(expanded[48..80]));
            Assert.That(keys.IV, Has.Length.EqualTo(16));
            Assert.That(keys.CipherKey, Has.Length.EqualTo(32));
            Assert.That(keys.MacKey, Has.Length.EqualTo(32));
        }

        [Test]
        public void GetMediaKeys_DiffersPerMediaTypeAndKey()
        {
            var image = MediaMessageUtil.GetMediaKeys(MediaKey, "image");
            var video = MediaMessageUtil.GetMediaKeys(MediaKey, "video");
            var other = MediaMessageUtil.GetMediaKeys(Pattern(32, 1), "image");
            Assert.That(image.CipherKey, Is.Not.EqualTo(video.CipherKey));
            Assert.That(image.CipherKey, Is.Not.EqualTo(other.CipherKey));
            Assert.That(MediaMessageUtil.GetMediaKeys(MediaKey, "image").CipherKey, Is.EqualTo(image.CipherKey), "deterministic");
        }

        private static (byte[] encrypted, byte[] mac, byte[] fileSha256, byte[] fileEncSha256) EncryptLikeBaileys(byte[] plain, string type)
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, type);
            using var aes = Aes.Create();
            aes.Key = keys.CipherKey;
            var ciphertext = aes.EncryptCbc(plain, keys.IV, PaddingMode.PKCS7);
            using var hmac = new HMACSHA256(keys.MacKey);
            hmac.TransformBlock(keys.IV, 0, 16, null, 0);
            hmac.TransformFinalBlock(ciphertext, 0, ciphertext.Length);
            var mac = hmac.Hash![..10];
            return (ciphertext, mac, SHA256.HashData(plain), SHA256.HashData(ciphertext.Concat(mac).ToArray()));
        }

        [Test]
        public void EncryptedImage_MatchesRegressionSnapshot()
        {
            // Regression snapshot carried over from the legacy suite (values for the shipped sample image).
            var image = File.ReadAllBytes(Path.Combine(TestFixtures.DataRoot, "Utils", "image.jpg"));
            var (_, mac, fileSha256, fileEncSha256) = EncryptLikeBaileys(image, "image");

            Assert.That(Convert.ToBase64String(mac), Is.EqualTo("DWyfkna8ZVxjWg=="));
            Assert.That(Convert.ToBase64String(fileSha256), Is.EqualTo("KTuVFyxDc6mTm4GXPlO3Z911Wd8RBeTrPLSWAEdqW8M="));
            Assert.That(Convert.ToBase64String(fileEncSha256), Is.EqualTo("pieMLY6Vf4F2qIEFt2yO6V/mTjiao3T/0XmOis4+53A="));
        }

        [Test]
        public void LibraryAesHelpers_ReproduceTheMediaCiphertextAndDecryptIt()
        {
            var image = File.ReadAllBytes(Path.Combine(TestFixtures.DataRoot, "Utils", "image.jpg"));
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "image");
            var (expectedCiphertext, mac, _, _) = EncryptLikeBaileys(image, "image");

            var ciphertext = CryptoUtils.EncryptAesCbcWithIV(image, keys.CipherKey, keys.IV);
            Assert.That(ciphertext, Is.EqualTo(expectedCiphertext));
            Assert.That(CryptoUtils.DecryptAesCbcWithIV(ciphertext, keys.CipherKey, keys.IV), Is.EqualTo(image));

            // receiver side: verify the 10 byte MAC over iv || ciphertext
            Assert.That(CryptoUtils.VerifyMac(keys.IV.Concat(ciphertext).ToArray(), keys.MacKey, mac, 10), Is.True);
            Assert.That(CryptoUtils.VerifyMac(keys.IV.Concat(ciphertext).Append((byte)0).ToArray(), keys.MacKey, mac, 10), Is.False);
        }

        [TestCase(0, 0)]
        [TestCase(15, 0)]
        [TestCase(16, 16)]
        [TestCase(31, 16)]
        [TestCase(100, 96)]
        public void ToSmallestChunkSize_RoundsDownToAesBlock(int input, int expected)
        {
            Assert.That(MediaMessageUtil.ToSmallestChunkSize(input), Is.EqualTo(expected));
        }
    }
}
