using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Binary-node accessors, padding, id generation and small encoding helpers.</summary>
    public class GenericUtilsTests
    {
        private static BinaryNode Tree() => new("iq", new BinaryNode[]
        {
            new("list") { attrs = { ["name"] = "a", ["value"] = "1" } },
            new("list") { attrs = { ["config_code"] = "b", ["config_value"] = "2" } },
            new("text") { content = Utf8("hello") },
            new("num") { content = new byte[] { 0x01, 0x02, 0x03 } },
            new("other"),
        });

        [Test]
        public void GetBinaryNodeChild_FindsFirstMatchOrNull()
        {
            Assert.That(GenericUtils.GetBinaryNodeChild(Tree(), "text")!.tag, Is.EqualTo("text"));
            Assert.That(GenericUtils.GetBinaryNodeChild(Tree(), "missing"), Is.Null);
            Assert.That(GenericUtils.GetBinaryNodeChild(null, "text"), Is.Null);
            Assert.That(GenericUtils.GetBinaryNodeChild(new BinaryNode("leaf"), "text"), Is.Null);
        }

        [Test]
        public void GetBinaryNodeChildren_FiltersByTag()
        {
            Assert.That(GenericUtils.GetBinaryNodeChildren(Tree(), "list"), Has.Length.EqualTo(2));
            Assert.That(GenericUtils.GetBinaryNodeChildren(Tree(), "missing"), Is.Empty);
            Assert.That(GenericUtils.GetBinaryNodeChildren(null, "list"), Is.Empty);
            Assert.That(GenericUtils.GetAllBinaryNodeChildren(Tree()), Has.Length.EqualTo(5));
            Assert.That(GenericUtils.GetAllBinaryNodeChildren(new BinaryNode("leaf")), Is.Empty);
        }

        [Test]
        public void ReduceBinaryNodeToDictionary_UsesNameOrConfigCode()
        {
            Assert.That(GenericUtils.ReduceBinaryNodeToDictionary(Tree(), "list"),
                Is.EqualTo(new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" }));
        }

        [Test]
        public void ChildContentAccessors()
        {
            Assert.That(GenericUtils.GetBinaryNodeChildString(Tree(), "text"), Is.EqualTo("hello"));
            Assert.That(GenericUtils.GetBinaryNodeChildString(Tree(), "missing"), Is.Null);
            Assert.That(GenericUtils.GetBinaryNodeChildBuffer(Tree(), "num"), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(GenericUtils.GetBinaryNodeChildBuffer(Tree(), "missing"), Is.Null);
            Assert.That(GenericUtils.GetBinaryNodeChildUInt(Tree(), "num", 3), Is.EqualTo(0x010203u));
            Assert.That(GenericUtils.GetBinaryNodeChildUInt(Tree(), "num", 2), Is.EqualTo(0x0102u));
            Assert.That(GenericUtils.GetBinaryNodeChildUInt(Tree(), "missing", 3), Is.EqualTo(0u));
        }

        [Test]
        public void BufferToUInt_IsBigEndian()
        {
            Assert.That(GenericUtils.BufferToUInt([0xff, 0xff, 0xff, 0xff], 4), Is.EqualTo(uint.MaxValue));
            Assert.That(GenericUtils.BufferToUInt([0x00, 0x01], 2), Is.EqualTo(1u));
            Assert.That(GenericUtils.BufferToUInt([0x01, 0x00], 2), Is.EqualTo(256u));
            Assert.That(GenericUtils.BufferToUInt([9, 9], 0), Is.EqualTo(0u));
        }

        [Test]
        public void GenerateMessageId_HasPrefixAndIsUnique()
        {
            var ids = Enumerable.Range(0, 200).Select(_ => GenericUtils.GenerateMessageID()).ToList();
            Assert.That(ids.All(id => id.StartsWith("BAE5") && id.Length == 16), Is.True);
            Assert.That(ids.All(id => id[4..].All(Uri.IsHexDigit)), Is.True);
            Assert.That(ids.Distinct().Count(), Is.EqualTo(200));
        }

        [Test]
        public void Padding_RoundTrips()
        {
            foreach (var length in new[] { 0, 1, 15, 16, 17, 500 })
            {
                var message = Pattern(length, length);
                var padded = GenericUtils.WriteRandomPadMax16(message);
                Assert.That(padded.Length, Is.GreaterThan(length));
                Assert.That(padded.Length - length, Is.InRange(1, 16));
                Assert.That(padded.UnpadRandomMax16(), Is.EqualTo(message), $"length {length}");
            }
        }

        [Test]
        public void UnpadRandomMax16_RejectsBadInput()
        {
            Assert.That(() => { Array.Empty<byte>().UnpadRandomMax16(); }, Throws.TypeOf<Exception>());
            Assert.That(() => { new byte[] { 1, 2, 9 }.UnpadRandomMax16(); }, Throws.TypeOf<Exception>(), "pad longer than data");
            Assert.That(new byte[] { 7, 7, 7, 3, 3, 3 }.UnpadRandomMax16(), Is.EqualTo(new byte[] { 7, 7, 7 }));
        }

        [Test]
        public void CombineArrays_Concatenates()
        {
            Assert.That(GenericUtils.CombineArrays([1, 2], [3]), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(GenericUtils.CombineArrays([], []), Is.Empty);
        }

        [Test]
        public void EncodingHelpers()
        {
            Assert.That(0x010203.EncodeBigEndian(3), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(0x01020304u.EncodeBigEndian(4), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            Assert.That(258.UInt16ToBigEndianBytes(), Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That("0a0bff".StringToByteArray(), Is.EqualTo(new byte[] { 10, 11, 255 }));
            Assert.That(new byte[] { 1, 2, 255 }.ToBase64(), Is.EqualTo("AQL/"));
            Assert.That(((byte[])null!).ToByteString(), Is.Null);
        }

        [Test]
        public void StringToUInt()
        {
            Assert.That("42".ToUInt32(), Is.EqualTo(42u));
            Assert.That(" 7\n".ToUInt32(), Is.EqualTo(7u));
            Assert.That("".ToUInt32(), Is.EqualTo(0u));
            Assert.That(((string?)null).ToUInt32(), Is.EqualTo(0u));
        }

        [Test, Ignore("Known bug: StringExtensions.ToUInt64 parses with Convert.ToUInt32 (overflow for values > uint.MaxValue) and throws NullReferenceException for null.")]
        public void StringToUInt64_HandlesWideValues()
        {
            Assert.That("4294967296".ToUInt64(), Is.EqualTo(4294967296ul));
            Assert.That(((string?)null).ToUInt64(), Is.EqualTo(0ul));
        }
    }
}
