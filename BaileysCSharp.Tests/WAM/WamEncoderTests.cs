using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.WAM;

namespace BaileysCSharp.Tests.WAM
{
    /// <summary>M7 part D: WAM encoding (WAM/encode.ts) and sendWAMBuffer. Golden hex comes from running upstream encodeWAM in node.</summary>
    public class WamEncoderTests
    {
        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        private static string Ser(int key, object? value, int flag) => Hex(WamEncoder.SerializeData(key, value, flag));

        [Test]
        public void Header_IsWamVersionRandomFlagSequenceBigEndianChannel()
        {
            Assert.That(Hex(WamEncoder.EncodeWAM(new BinaryInfo())), Is.EqualTo("57414d0501000000"));
            Assert.That(Hex(WamEncoder.EncodeWAM(new BinaryInfo { Sequence = 0x1234 })), Is.EqualTo("57414d0501123400"));
            Assert.That(() => WamEncoder.EncodeWAM(new BinaryInfo { Sequence = 65536 }), Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public void BinaryInfo_Defaults()
        {
            var info = new BinaryInfo();
            Assert.That(info.ProtocolVersion, Is.EqualTo(5));
            Assert.That(info.Sequence, Is.EqualTo(0));
            Assert.That(info.Events, Is.Empty);
            Assert.That(info.Buffer, Is.Empty);
        }

        [Test]
        public void SerializeData_ZeroAndOne_AreHeaderOnly()
        {
            Assert.That(Ser(10, 0, WamConstants.FLAG_FIELD), Is.EqualTo("120a"));   // flag 2 | (1<<4)
            Assert.That(Ser(10, 1L, WamConstants.FLAG_FIELD), Is.EqualTo("220a"));  // flag 2 | (2<<4)
            Assert.That(Ser(10, 0.0, WamConstants.FLAG_FIELD), Is.EqualTo("120a")); // integer-valued double is an integer, as in JS
        }

        [Test]
        public void SerializeData_Int8Boundaries()
        {
            Assert.That(Ser(10, -128, 2), Is.EqualTo("320a80"));
            Assert.That(Ser(10, 127, 2), Is.EqualTo("320a7f"));
            Assert.That(Ser(10, 2, 2), Is.EqualTo("320a02"));
            Assert.That(Ser(10, -1, 2), Is.EqualTo("320aff"));
        }

        [Test]
        public void SerializeData_Int16AndInt32()
        {
            Assert.That(Ser(10, 128, 2), Is.EqualTo("420a8000"));
            Assert.That(Ser(10, -129, 2), Is.EqualTo("420a7fff"));
            Assert.That(Ser(10, 32767, 2), Is.EqualTo("420aff7f"));
            Assert.That(Ser(10, -32768, 2), Is.EqualTo("420a0080"));
            Assert.That(Ser(10, 32768, 2), Is.EqualTo("520a00800000"));
            Assert.That(Ser(10, 2147483647L, 2), Is.EqualTo("520affffff7f"));
            Assert.That(Ser(10, -2147483648L, 2), Is.EqualTo("520a00000080"));
        }

        [Test]
        public void SerializeData_DoubleForBeyondInt32AndFractions()
        {
            Assert.That(Ser(10, 2147483648L, 2), Is.EqualTo("720a000000000000e041"));
            Assert.That(Ser(10, 3000000000L, 2), Is.EqualTo("720a000000c00b5ae641"));
            Assert.That(Ser(10, 1.5, 2), Is.EqualTo("720a000000000000f83f"));
            Assert.That(Ser(10, -2147483649L, 2), Is.EqualTo("720a000020000000e0c1"));
        }

        [Test]
        public void SerializeData_Null_OnlyForGlobals()
        {
            Assert.That(Ser(10, null, WamConstants.FLAG_GLOBAL), Is.EqualTo("000a"));
            Assert.That(Ser(300, null, WamConstants.FLAG_GLOBAL), Is.EqualTo("082c01"));
            Assert.That(() => WamEncoder.SerializeData(10, null, WamConstants.FLAG_FIELD), Throws.TypeOf<ArgumentException>());
        }

        [Test]
        public void SerializeData_Strings()
        {
            Assert.That(Ser(10, "", 2), Is.EqualTo("820a00"));
            Assert.That(Ser(10, "abc", 2), Is.EqualTo("820a03616263"));
            Assert.That(Ser(10, new string('a', 255), 2), Is.EqualTo("820aff" + string.Concat(Enumerable.Repeat("61", 255))));

            var s256 = Ser(10, new string('a', 256), 2);
            Assert.That(s256, Does.StartWith("920a0001"));
            Assert.That(s256.Length, Is.EqualTo(("920a0001".Length) + 512));

            // length is in UTF-8 bytes, not chars
            Assert.That(Ser(10, "é", 2), Is.EqualTo("820a02c3a9"));

            var big = Ser(10, new string('a', 65536), 2);
            Assert.That(big, Does.StartWith("a20a00000100"));
        }

        [Test]
        public void SerializeData_KeyAtLeast256_UsesFlagByteAndUInt16LE()
        {
            Assert.That(Ser(255, 0, 1), Is.EqualTo("11ff"));
            Assert.That(Ser(256, 0, 1), Is.EqualTo("190001"));
            Assert.That(Ser(4358, 0, 1), Is.EqualTo("190611"));
            Assert.That(Ser(4358, 5, 1), Is.EqualTo("39061105"));
            Assert.That(Ser(4358, "a", 1), Is.EqualTo("8906110161"));
            Assert.That(() => WamEncoder.SerializeData(65536, 0, 1), Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public void EncodeWAM_FullEvents_MatchUpstreamBytes()
        {
            var longName = string.Concat(Enumerable.Repeat("é", 130));
            var info = new BinaryInfo();

            var e1 = new WamEvent("WamDroppedEvent");
            e1.Props.Add("droppedEventCode", 5);
            e1.Props.Add("droppedEventCount", 300);
            e1.Props.Add("isFromWamsys", true);
            e1.Globals.Add("appBuild", 4);
            e1.Globals.Add("abKey2", "abc");
            e1.Globals.Add("commitTime", null);
            e1.Globals.Add("sequenceNumber", 70000);

            var e2 = new WamEvent("MetaVerifiedInteraction");
            e2.Props.Add("businessOwnerJid", longName);
            e2.Props.Add("businessOwnerPlatform", 2);
            e2.Props.Add("metaVerifiedInteractionAction", 3);
            e2.Globals.Add("sequenceNumber", 1);

            var e3 = new WamEvent("WamDroppedEvent");
            e3.Props.Add("droppedEventCode", 0);
            e3.Props.Add("droppedEventCount", 3000000000L);
            e3.Props.Add("isFromWamsys", false);

            var e4 = new WamEvent("WamDroppedEvent");
            e4.Props.Add("droppedEventCode", -129);
            e4.Props.Add("droppedEventCount", 1.5);
            e4.Props.Add("isFromWamsys", 1);

            info.Events.AddRange(new[] { e1, e2, e3, e4 });

            var expected = "57414d05010000003879060488791103616263002f58690d70110100390611ff31010541022c01260328690d390613ff91010401"
                + string.Concat(Enumerable.Repeat("c3a9", 130))
                + "310202360303390611ff11017102000000c00b5ae6411603390611ff41017fff7102000000000000f83f2603";

            var bytes = WamEncoder.EncodeWAM(info);
            Assert.That(Hex(bytes), Is.EqualTo(expected));
            Assert.That(info.Buffer.Sum(b => b.Length), Is.EqualTo(bytes.Length));
        }

        [Test]
        public void EncodeWAM_EnumNamesResolveToTheSameBytesAsNumbers()
        {
            WamEvent Make(object platform, object action)
            {
                var e = new WamEvent("MetaVerifiedInteraction");
                e.Props.Add("businessOwnerPlatform", platform);
                e.Props.Add("metaVerifiedInteractionAction", action);
                e.Globals.Add("appBuild", platform is string ? "RELEASE" : 4);
                return e;
            }

            var byName = new BinaryInfo(); byName.Events.Add(Make("SMBI", "MV_INTERACTION_ACTION_CLICK_MV_EDUCATION_LINK"));
            var byNumber = new BinaryInfo(); byNumber.Events.Add(Make(2, 3));
            Assert.That(Hex(WamEncoder.EncodeWAM(byName)), Is.EqualTo(Hex(WamEncoder.EncodeWAM(byNumber))));

            var bad = new BinaryInfo(); bad.Events.Add(Make("NOPE", 3));
            Assert.That(() => WamEncoder.EncodeWAM(bad), Throws.TypeOf<ArgumentException>().With.Message.Contain("NOPE"));
        }

        [Test]
        public void Constants_LoadKnownEventAndGlobal()
        {
            var e = WamConstants.GetEvent("WamDroppedEvent");
            Assert.That(e.Id, Is.EqualTo(4358));
            Assert.That(e.Weight, Is.EqualTo(1));
            Assert.That(e.WamChannel, Is.EqualTo("regular"));
            Assert.That(e.Props["droppedEventCount"].Id, Is.EqualTo(2));
            Assert.That(e.Props["droppedEventCount"].Type.Name, Is.EqualTo("integer"));

            var g = WamConstants.GetGlobal("appBuild");
            Assert.That(g.Id, Is.EqualTo(1657));
            Assert.That(g.Type.Enum!["RELEASE"], Is.EqualTo(4));
            Assert.That(WamConstants.GetGlobal("abKey2").Type.Name, Is.EqualTo("string"));

            Assert.That(WamConstants.Events.Count, Is.EqualTo(313));
            Assert.That(WamConstants.Globals.Count, Is.EqualTo(48));
        }

        [Test]
        public void UnknownNames_ThrowClearErrors()
        {
            Assert.That(() => WamConstants.GetEvent("Nope"), Throws.TypeOf<ArgumentException>().With.Message.Contain("Nope"));
            Assert.That(() => WamConstants.GetGlobal("Nope"), Throws.TypeOf<ArgumentException>().With.Message.Contain("Nope"));

            var badEvent = new BinaryInfo(); badEvent.Events.Add(new WamEvent("Nope"));
            Assert.That(() => WamEncoder.EncodeWAM(badEvent), Throws.TypeOf<ArgumentException>());

            var badProp = new BinaryInfo(); var e = new WamEvent("WamDroppedEvent"); e.Props.Add("nope", 1); badProp.Events.Add(e);
            Assert.That(() => WamEncoder.EncodeWAM(badProp), Throws.TypeOf<ArgumentException>().With.Message.Contain("nope"));

            var badGlobal = new BinaryInfo(); var g = new WamEvent("WamDroppedEvent"); g.Globals.Add("nope", 1); badGlobal.Events.Add(g);
            Assert.That(() => WamEncoder.EncodeWAM(badGlobal), Throws.TypeOf<ArgumentException>().With.Message.Contain("nope"));
        }

        [Test]
        public void SendWAMBufferNode_IsTheStatsIq()
        {
            var payload = new byte[] { 1, 2, 3 };
            var iq = BaseSocket.BuildSendWAMBufferNode(payload, "tag.1-5", 1700000000);
            Assert.That(iq.tag, Is.EqualTo("iq"));
            Assert.That(iq.attrs, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["to"] = "@s.whatsapp.net", ["id"] = "tag.1-5", ["xmlns"] = "w:stats", ["type"] = "set",
            }));
            var add = ((BinaryNode[])iq.content).Single();
            Assert.That(add.tag, Is.EqualTo("add"));
            Assert.That(add.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["t"] = "1700000000" }));
            Assert.That((byte[])add.content, Is.EqualTo(payload));
        }
    }
}
