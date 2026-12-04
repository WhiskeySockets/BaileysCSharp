using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Utils;
using System.Security.Cryptography;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Download-side verification: file = ciphertext || HMAC-SHA256(macKey, iv || ciphertext)[0..10].</summary>
    public class MediaMacTests
    {
        private static readonly byte[] MediaKey = Pattern(32, 9);

        private static (byte[] file, byte[] plain) Encrypt(Core.Types.Media.MediaDecryptionKeyInfo keys)
        {
            var plain = Pattern(1000, 4);
            using var aes = Aes.Create();
            aes.Key = keys.CipherKey;
            aes.IV = keys.IV;
            var cipher = aes.EncryptCbc(plain, keys.IV, PaddingMode.PKCS7);
            var mac = HMACSHA256.HashData(keys.MacKey, keys.IV.Concat(cipher).ToArray()).AsSpan(0, 10).ToArray();
            return (cipher.Concat(mac).ToArray(), plain);
        }

        [Test]
        public void ValidFile_DecryptsToThePlaintext()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "image");
            var (file, plain) = Encrypt(keys);

            Assert.That(MediaMessageUtil.DecryptDownloadedMedia(file, keys), Is.EqualTo(plain));
        }

        [Test]
        public void ValidFile_WithMatchingFileEncSha256_Passes()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "image");
            var (file, plain) = Encrypt(keys);

            Assert.That(MediaMessageUtil.DecryptDownloadedMedia(file, keys, fileEncSha256: SHA256.HashData(file)), Is.EqualTo(plain));
        }

        [Test]
        public void TamperedCiphertext_Throws()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "image");
            var (file, _) = Encrypt(keys);
            file[5] ^= 0x01;

            var ex = Assert.Throws<Boom>(() => MediaMessageUtil.DecryptDownloadedMedia(file, keys));
            Assert.That(ex!.Message, Does.Contain("MAC"));
        }

        [Test]
        public void TamperedMac_Throws()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "image");
            var (file, _) = Encrypt(keys);
            file[^1] ^= 0x80;

            Assert.Throws<Boom>(() => MediaMessageUtil.DecryptDownloadedMedia(file, keys));
        }

        [Test]
        public void WrongKeyType_Throws()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "image");
            var (file, _) = Encrypt(keys);

            Assert.Throws<Boom>(() => MediaMessageUtil.DecryptDownloadedMedia(file, MediaMessageUtil.GetMediaKeys(MediaKey, "video")));
        }

        [Test]
        public void FileEncSha256Mismatch_Throws()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "image");
            var (file, _) = Encrypt(keys);

            var ex = Assert.Throws<Boom>(() => MediaMessageUtil.DecryptDownloadedMedia(file, keys, fileEncSha256: SHA256.HashData([1, 2, 3])));
            Assert.That(ex!.Message, Does.Contain("fileEncSha256"));
        }

        [Test]
        public void TooShortFile_Throws()
        {
            var keys = MediaMessageUtil.GetMediaKeys(MediaKey, "image");
            Assert.Throws<Boom>(() => MediaMessageUtil.DecryptDownloadedMedia(new byte[10], keys));
        }

    }
}
