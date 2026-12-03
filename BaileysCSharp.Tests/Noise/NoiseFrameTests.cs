using BaileysCSharp.Core.Utils;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Noise
{
    /// <summary>
    /// The noise transport frame header: 3-byte big-endian payload length.
    /// Reference (Baileys noise-handler.ts): frame.writeUInt8(len >> 16, 0); frame.writeUInt16BE(len &amp; 0xffff, 1).
    /// </summary>
    public class NoiseFrameTests
    {
        [TestCase("000000", 0)]
        [TestCase("000001", 1)]
        [TestCase("0000ff", 255)]
        [TestCase("000100", 256)]
        [TestCase("00ffff", 65535)]
        [TestCase("010000", 65536)]   // regression: the old reader computed `b0 >> 16`, which always yielded 0 here
        [TestCase("010001", 65537)]
        [TestCase("123456", 0x123456)]
        [TestCase("100000", 1 << 20)]
        [TestCase("ffffff", 0xFFFFFF)]
        public void ReadLength_IsBigEndian24Bit(string header, int expected)
        {
            Assert.That(NoiseFrame.ReadLength(Hex(header)), Is.EqualTo(expected));
        }

        [Test]
        public void ReadLength_IgnoresBytesAfterTheHeader()
        {
            Assert.That(NoiseFrame.ReadLength(Hex("010203 aabbcc")), Is.EqualTo(0x010203));
        }

        [TestCase("")]
        [TestCase("01")]
        [TestCase("0102")]
        public void ReadLength_ShortInput_Throws(string header)
        {
            Assert.That(() => { NoiseFrame.ReadLength(Hex(header)); }, Throws.TypeOf<ArgumentException>());
        }

        [TestCase(0, "000000")]
        [TestCase(1, "000001")]
        [TestCase(256, "000100")]
        [TestCase(65535, "00ffff")]
        [TestCase(65536, "010000")]
        [TestCase(70_000, "011170")]
        [TestCase(1 << 20, "100000")]
        [TestCase(0xFFFFFF, "ffffff")]
        public void WriteLength_ProducesExpectedBytes(int length, string expected)
        {
            var buffer = new byte[3];
            NoiseFrame.WriteLength(length, buffer);
            Assert.That(ToHex(buffer), Is.EqualTo(expected));
        }

        [Test]
        public void WriteLength_MatchesBaileysFormulaAndRoundTrips()
        {
            var buffer = new byte[3];
            foreach (var length in new[] { 0, 1, 2, 127, 128, 255, 256, 4095, 65535, 65536, 65537, 1_000_000, 0xFFFFFE, 0xFFFFFF })
            {
                NoiseFrame.WriteLength(length, buffer);
                Assert.That(buffer[0], Is.EqualTo((byte)(length >> 16)), $"{length}");
                Assert.That((buffer[1] << 8) | buffer[2], Is.EqualTo(length & 0xffff), $"{length}");
                Assert.That(NoiseFrame.ReadLength(buffer), Is.EqualTo(length));
            }
        }

        [TestCase(-1)]
        [TestCase(0x1000000)]
        [TestCase(int.MaxValue)]
        public void WriteLength_OutOfRange_Throws(int length)
        {
            Assert.That(() => { NoiseFrame.WriteLength(length, new byte[3]); }, Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public void WriteLength_ShortDestination_Throws()
        {
            Assert.That(() => { NoiseFrame.WriteLength(1, new byte[2]); }, Throws.TypeOf<ArgumentException>());
        }
    }
}
