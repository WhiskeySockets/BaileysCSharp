using BaileysCSharp.Core.Utils.Extensions;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>
    /// Slice helpers emulate JavaScript Array/Buffer.slice (negative indices count from the end) because the
    /// ported Baileys code uses them heavily, e.g. content.slice(0, -32) / content.slice(-32) for value MACs.
    /// </summary>
    public class ArrayExtensionsTests
    {
        private static readonly int[] Ten = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9];

        [Test]
        public void Slice_MacSplit_LikeBaileys()
        {
            var buffer = Convert.FromBase64String("Q9QximJn3r0imIXilMioUt6XLzDAGe4HTQup189OgKvsfu7M5N/g/bHN/5L3m3vGOgqPwaYfGsb4i43bSYo3MzKFKZgkqX0LCISFjQtxK64yo/M3VbO2OJoTfZLMIq89");

            var body = buffer.Slice(0, -32);
            var mac = buffer.Slice(-32);

            Assert.That(mac.Length, Is.EqualTo(32));
            Assert.That(Convert.ToBase64String(mac), Is.EqualTo("MoUpmCSpfQsIhIWNC3ErrjKj8zdVs7Y4mhN9kswirz0="));
            Assert.That(body.Length, Is.EqualTo(buffer.Length - 32));
            Assert.That(body.Concat(mac).ToArray(), Is.EqualTo(buffer));
        }

        [TestCase(0, 3, new[] { 0, 1, 2 })]
        [TestCase(2, 5, new[] { 2, 3, 4 })]
        [TestCase(0, -1, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 })]
        [TestCase(0, -10, new int[0])]
        [TestCase(3, 3, new int[0])]
        [TestCase(5, 2, new int[0])]
        [TestCase(8, 100, new[] { 8, 9 })]
        public void Slice_StartEnd_LikeJavaScript(int start, int end, int[] expected)
        {
            Assert.That(Ten.Slice(start, end), Is.EqualTo(expected));
        }

        [TestCase(0, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 })]
        [TestCase(7, new[] { 7, 8, 9 })]
        [TestCase(10, new int[0])]
        [TestCase(-3, new[] { 7, 8, 9 })]
        [TestCase(-10, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 })]
        public void Slice_StartOnly_LikeJavaScript(int start, int[] expected)
        {
            Assert.That(Ten.Slice(start), Is.EqualTo(expected));
        }

        [Test, Ignore("Known bug: Slice(start<0, end) takes 'end' elements instead of end-(length+start) ones; JS [0..9].slice(-4, 8) is [6,7].")]
        public void Slice_NegativeStartWithEnd_LikeJavaScript()
        {
            Assert.That(Ten.Slice(-4, 8), Is.EqualTo(new[] { 6, 7 }));
            Assert.That(Ten.Slice(-4, -1), Is.EqualTo(new[] { 6, 7, 8 }));
        }

        [Test]
        public void SubArray_ReturnsEmptyWhenOutOfRange()
        {
            Assert.That(Ten.SubArray(2, 3), Is.EqualTo(new[] { 2, 3, 4 }));
            Assert.That(Ten.SubArray(8, 5), Is.Empty);
            Assert.That(Ten.SubArray(-1, 2), Is.Empty);
            Assert.That(Ten.SubArray(0, 0), Is.Empty);
            Assert.That(Array.Empty<int>().SubArray(0, 1), Is.Empty);
            Assert.That(Ten.SubArray(0, 10), Is.SameAs(Ten), "full range returns the same array");
        }

        [Test]
        public void Set_CopiesAtOffset()
        {
            var target = new byte[6];
            target.Set(new byte[] { 1, 2, 3 }, 2);
            Assert.That(target, Is.EqualTo(new byte[] { 0, 0, 1, 2, 3, 0 }));
        }

        [Test]
        public void Compare_CountsDifferencesAndFlagsLengthMismatch()
        {
            Assert.That(new byte[] { 1, 2, 3 }.Compare(new byte[] { 1, 2, 3 }), Is.EqualTo(0));
            Assert.That(new byte[] { 1, 2, 3 }.Compare(new byte[] { 1, 9, 9 }), Is.EqualTo(2));
            Assert.That(new byte[] { 1, 2 }.Compare(new byte[] { 1, 2, 3 }), Is.EqualTo(-1));
        }

        [Test]
        public void Map_FlattensProjection()
        {
            Assert.That(new[] { 1, 2, 3 }.Map(i => Enumerable.Repeat(i, i)), Is.EqualTo(new[] { 1, 2, 2, 3, 3, 3 }));
        }

        [Test]
        public void Uint16Accessors_RoundTrip()
        {
            var bytes = new byte[4];
            bytes.SetUint16(2, 0xBEEF);
            Assert.That(bytes.GetUint16(2), Is.EqualTo((ushort)0xBEEF));
            Assert.That(bytes.GetUint16(0), Is.EqualTo((ushort)0));
        }
    }
}
