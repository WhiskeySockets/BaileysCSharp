using BaileysCSharp.Core.WABinary;
using System.IO.Compression;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>zlib inflate used for compressed binary frames and history sync blobs.</summary>
    public class InflateTests
    {
        [Test]
        public void Inflate_CapturedZlibBuffer()
        {
            var buffer = Convert.FromBase64String("eAHjYLHS5pIyMje3NDe3tDA0t3Qo1ivPSCwpTiwo0MtLLRHidcnPS8xJUfBKzCtOzQMAE8oNnQ==");

            var inflated = BufferReader.Inflate(buffer);

            Assert.That(Convert.ToBase64String(inflated),
                Is.EqualTo("CAQ6KwoaMjc3OTc3OTgxNzlAcy53aGF0c2FwcC5uZXQSDURvbmFsZCBKYW5zZW4="));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(1000)]
        [TestCase(300_000)]
        public void Inflate_RoundTripsZLibStreamOutput(int length)
        {
            var original = Pattern(length, length).Concat(new byte[length]).ToArray(); // random + compressible
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(original);

            Assert.That(BufferReader.Inflate(ms.ToArray()), Is.EqualTo(original));
        }

        [Test]
        public void Deflate_DecompressesRawDeflateStreams()
        {
            // BufferReader.Deflate is (confusingly named) a raw-deflate *decompressor*.
            var original = Pattern(5000, 2);
            using var ms = new MemoryStream();
            using (var d = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                d.Write(original);
            Assert.That(BufferReader.Deflate(ms.ToArray()), Is.EqualTo(original));
        }
    }
}
