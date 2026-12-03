using System.Text.Json;
using BaileysCSharp.Core.Utils.Json;

namespace BaileysCSharp.Tests.Auth
{
    public class BufferJsonTests
    {
        private static readonly byte[] Sample = [1, 2, 3, 250, 0, 255];
        private static byte[]? ReadBytes(string json) => JsonSerializer.Deserialize<byte[]>(json, BufferJson.Options);

        [Test]
        public void Write_UsesBufferBase64Form_WithoutEscapingPlus()
        {
            var bytes = new byte[] { 0xfb, 0xff, 0xbe }; // base64 "+/++"
            var json = JsonSerializer.Serialize(bytes, BufferJson.Options);
            Assert.That(json, Is.EqualTo("{\"type\":\"Buffer\",\"data\":\"+/++\"}"));
        }

        [Test]
        public void Read_Base64Form() =>
            Assert.That(ReadBytes($"{{\"type\":\"Buffer\",\"data\":\"{Convert.ToBase64String(Sample)}\"}}"), Is.EqualTo(Sample));

        [Test]
        public void Read_Base64Form_PropertyOrderDoesNotMatter() =>
            Assert.That(ReadBytes($"{{\"data\":\"{Convert.ToBase64String(Sample)}\",\"type\":\"Buffer\"}}"), Is.EqualTo(Sample));

        [Test]
        public void Read_LegacyNodeArrayForm() =>
            Assert.That(ReadBytes("{\"type\":\"Buffer\",\"data\":[1,2,3,250,0,255]}"), Is.EqualTo(Sample));

        [Test]
        public void Read_BareArray() =>
            Assert.That(ReadBytes("[1,2,3,250,0,255]"), Is.EqualTo(Sample));

        [Test]
        public void Read_NumericKeysForm_OrderedByKey() =>
            Assert.That(ReadBytes("{\"2\":3,\"0\":1,\"1\":2,\"10\":9}"), Is.EqualTo(new byte[] { 1, 2, 3, 9 }));

        [Test]
        public void Read_PlainBase64String() =>
            Assert.That(ReadBytes($"\"{Convert.ToBase64String(Sample)}\""), Is.EqualTo(Sample));

        [Test]
        public void Read_EmptyBufferAndNull()
        {
            Assert.That(ReadBytes("{\"type\":\"Buffer\",\"data\":\"\"}"), Is.Empty);
            Assert.That(ReadBytes("null"), Is.Null);
        }

        [TestCase("{}")]
        [TestCase("{\"type\":\"Other\",\"data\":\"AQ==\"}")]
        [TestCase("{\"a\":1}")]
        [TestCase("{\"0\":\"x\"}")]
        [TestCase("{\"type\":\"Buffer\",\"data\":\"***\"}")]
        [TestCase("5")]
        public void Read_InvalidForms_Throw(string json) =>
            Assert.Throws<JsonException>(() => ReadBytes(json));

        [Test]
        public void RoundTrip_InsideObject()
        {
            var pair = new BaileysCSharp.Core.Signal.LibSignal.KeyPair { Private = Sample, Public = [9, 8, 7] };
            var json = JsonSerializer.Serialize(pair, BufferJson.Options);
            var back = JsonSerializer.Deserialize<BaileysCSharp.Core.Signal.LibSignal.KeyPair>(json, BufferJson.Options)!;
            Assert.That(back.Private, Is.EqualTo(Sample));
            Assert.That(back.Public, Is.EqualTo(new byte[] { 9, 8, 7 }));
        }

        private static long ReadLong(string json) => JsonSerializer.Deserialize<long>(json, BufferJson.Options);

        [Test]
        public void Long_PlainAndStringForms()
        {
            Assert.That(ReadLong("1712123250547"), Is.EqualTo(1712123250547));
            Assert.That(ReadLong("\"1712123250547\""), Is.EqualTo(1712123250547));
            Assert.That(ReadLong("-5"), Is.EqualTo(-5));
        }

        [Test]
        public void Long_ProtobufJsObjectForm()
        {
            const long value = 1712123250547;
            var low = unchecked((int)(value & 0xFFFFFFFF));
            var high = (int)(value >> 32);
            Assert.That(ReadLong($"{{\"low\":{low},\"high\":{high},\"unsigned\":false}}"), Is.EqualTo(value));
            Assert.That(ReadLong("{\"low\":-1,\"high\":-1,\"unsigned\":false}"), Is.EqualTo(-1));
            // low emitted as an unsigned 32-bit number
            Assert.That(ReadLong($"{{\"low\":{(uint)low},\"high\":{high},\"unsigned\":true}}"), Is.EqualTo(value));
        }

        [Test]
        public void Long_WritesPlainNumber_AndNullable()
        {
            Assert.That(JsonSerializer.Serialize(5L, BufferJson.Options), Is.EqualTo("5"));
            Assert.That(JsonSerializer.Deserialize<long?>("{\"low\":7,\"high\":0}", BufferJson.Options), Is.EqualTo(7));
            Assert.That(JsonSerializer.Deserialize<long?>("null", BufferJson.Options), Is.Null);
        }

        [Test]
        public void Long_InvalidThrows() =>
            Assert.Throws<JsonException>(() => ReadLong("{\"low\":1}"));
    }
}
