using System.Security.Cryptography;
using System.Text;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.WABinary
{
    /// <summary>
    /// Token dictionary v3 (Baileys DICT_VERSION = 3) and the JID wire forms of upstream WABinary/decode.ts + encode.ts.
    /// The fingerprints below were computed from E:\Github\Baileys\src\WABinary\constants.ts (SINGLE_BYTE_TOKENS joined by LF,
    /// each DOUBLE_BYTE_TOKENS row joined by LF, SHA-256 of the UTF-8 bytes).
    /// </summary>
    public class BinaryNodeV3DictionaryTests
    {
        private static byte[] Encode(BinaryNode node) => BufferWriter.EncodeBinaryNode(node).ToByteArray();
        private static BinaryNode Decode(byte[] frame) => BufferReader.DecodeDecompressedBinaryNode(frame)!;

        private static string Fingerprint(IEnumerable<string> tokens) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", tokens))));

        [Test]
        public void TokenTables_MatchUpstreamV3Fingerprints()
        {
            Assert.That(Constants.SINGLE_BYTE_TOKENS, Has.Length.EqualTo(236));
            Assert.That(Constants.DOUBLE_BYTE_TOKENS, Has.Length.EqualTo(4));
            Assert.That(Fingerprint(Constants.SINGLE_BYTE_TOKENS), Is.EqualTo("1E8302D2ABA0D8C40D09FD79FC9C70347350CB00926DD0E3565683B347BE35A5"));
            Assert.That(Fingerprint(Constants.DOUBLE_BYTE_TOKENS[0]), Is.EqualTo("C19C763B07F7684FC58490EB838873EDEEC498D59BF4D56BBB33D8E7AF4CB112"));
            Assert.That(Fingerprint(Constants.DOUBLE_BYTE_TOKENS[1]), Is.EqualTo("E8894A798E1D92BC5F5F5CD1C2FFEEF43A5C03ACB1775B34D121FFE0A19B8F6A"));
            Assert.That(Fingerprint(Constants.DOUBLE_BYTE_TOKENS[2]), Is.EqualTo("8F4081781E324D9AB95574B01FF37A44753403CEBD0D1FEEEB985661CC86CAE8"));
            Assert.That(Fingerprint(Constants.DOUBLE_BYTE_TOKENS[3]), Is.EqualTo("8E397AEC42A6A503621910CF3D7A8F9E287E94192031265B6E55519E0E19FADC"));
        }

        [Test]
        public void TokenTables_KnownUpstreamIndexes()
        {
            Assert.That(Constants.SINGLE_BYTE_TOKENS[25], Is.EqualTo("iq"));
            Assert.That(Constants.SINGLE_BYTE_TOKENS[17], Is.EqualTo("to"));
            Assert.That(Constants.SINGLE_BYTE_TOKENS[22], Is.EqualTo("xmlns"));
            Assert.That(Constants.SINGLE_BYTE_TOKENS[28], Is.EqualTo("g.us"));
            Assert.That(Constants.SINGLE_BYTE_TOKENS[235], Is.EqualTo("screen_height"));
            Assert.That(Constants.DOUBLE_BYTE_TOKENS[0][0], Is.EqualTo("read-self"));
            Assert.That(Constants.DOUBLE_BYTE_TOKENS[0][255], Is.EqualTo("mute_v2"));
            Assert.That(Constants.DOUBLE_BYTE_TOKENS[1][0], Is.EqualTo("reject"));
            Assert.That(Constants.DOUBLE_BYTE_TOKENS[2][0], Is.EqualTo("64"));
            Assert.That(Constants.DOUBLE_BYTE_TOKENS[3][0], Is.EqualTo("1724"));
            Assert.That(Constants.DOUBLE_BYTE_TOKENS[3][255], Is.EqualTo("1961"));
        }

        [Test]
        public void Tags_MatchUpstream()
        {
            Assert.That(Constants.TAGS.LIST_EMPTY, Is.EqualTo(0));
            Assert.That(Constants.TAGS.DICTIONARY_0, Is.EqualTo(236));
            Assert.That(Constants.TAGS.DICTIONARY_3, Is.EqualTo(239));
            Assert.That(Constants.TAGS.INTEROP_JID, Is.EqualTo(245));
            Assert.That(Constants.TAGS.FB_JID, Is.EqualTo(246));
            Assert.That(Constants.TAGS.AD_JID, Is.EqualTo(247));
            Assert.That(Constants.TAGS.LIST_8, Is.EqualTo(248));
            Assert.That(Constants.TAGS.LIST_16, Is.EqualTo(249));
            Assert.That(Constants.TAGS.JID_PAIR, Is.EqualTo(250));
            Assert.That(Constants.TAGS.HEX_8, Is.EqualTo(251));
            Assert.That(Constants.TAGS.BINARY_8, Is.EqualTo(252));
            Assert.That(Constants.TAGS.BINARY_20, Is.EqualTo(253));
            Assert.That(Constants.TAGS.BINARY_32, Is.EqualTo(254));
            Assert.That(Constants.TAGS.NIBBLE_8, Is.EqualTo(255));
            Assert.That(Constants.TAGS.PACKED_MAX, Is.EqualTo(127));
        }

        [Test]
        public void NoiseHeader_AdvertisesDictionaryVersion3()
        {
            Assert.That(Constants.NOISE_WA_HEADER, Is.EqualTo(new byte[] { 87, 65, 6, 3 }));
        }

        [Test]
        public void EveryToken_EncodesToItsIndexAndRoundTrips()
        {
            var seen = new HashSet<string>();
            void Check(string token, byte[] expectedTail)
            {
                if (token.Length == 0 || !seen.Add(token)) return;
                var node = new BinaryNode("iq") { attrs = { ["type"] = token } };
                var bytes = Encode(node);
                // 00 f8 03 <iq> <type=04> <value tail>
                Assert.That(bytes[5..], Is.EqualTo(expectedTail), token);
                Assert.That(Decode(bytes).attrs["type"], Is.EqualTo(token));
            }

            for (var i = 0; i < Constants.DOUBLE_BYTE_TOKENS.Length; i++)
                for (var j = 0; j < Constants.DOUBLE_BYTE_TOKENS[i].Length; j++)
                    Check(Constants.DOUBLE_BYTE_TOKENS[i][j], new[] { (byte)(236 + i), (byte)j });
            // single-byte tokens last so that duplicates across tables (none upstream) would resolve like TOKEN_MAP does
            for (var i = 1; i < Constants.SINGLE_BYTE_TOKENS.Length; i++)
                Check(Constants.SINGLE_BYTE_TOKENS[i], new[] { (byte)i });
        }

        // ------------------------------------------------------------------ JID wire forms

        [TestCase("123456789:5@lid", 1)]
        [TestCase("123456789:5@hosted", 128)]
        [TestCase("123456789:5@hosted.lid", 129)]
        public void DeviceJid_RoundTripsAsAdJidWithDomainType(string jid, int domainType)
        {
            var bytes = Encode(new BinaryNode("iq") { attrs = { ["to"] = jid } });
            // 00 f8 03 iq(19) to(11) AD_JID domainType device ...
            Assert.That(bytes[4], Is.EqualTo(0x11));
            Assert.That(bytes[5], Is.EqualTo(0xf7));
            Assert.That(bytes[6], Is.EqualTo(domainType));
            Assert.That(bytes[7], Is.EqualTo(5));
            Assert.That(Decode(bytes).attrs["to"], Is.EqualTo(jid));
        }

        [TestCase("123456789@hosted")]
        [TestCase("123456789@hosted.lid")]
        [TestCase("123456789@lid")]
        [TestCase("27665245067@s.whatsapp.net")]
        public void DevicelessJid_RoundTripsAsJidPair(string jid)
        {
            var bytes = Encode(new BinaryNode("iq") { attrs = { ["to"] = jid } });
            Assert.That(bytes[5], Is.EqualTo(0xfa));
            Assert.That(Decode(bytes).attrs["to"], Is.EqualTo(jid));
        }

        [Test]
        public void Decode_AdJid_AllDomainTypes()
        {
            // AD_JID domain device user(raw "abc")
            static string Dec(byte domain) => Decode(Hex("00 f8 03 19 11 f7 " + domain.ToString("x2") + " 07 fc 03 61 62 63")).attrs["to"];
            Assert.That(Dec(0), Is.EqualTo("abc:7@s.whatsapp.net"));
            Assert.That(Dec(1), Is.EqualTo("abc:7@lid"));
            Assert.That(Dec(128), Is.EqualTo("abc:7@hosted"));
            Assert.That(Dec(129), Is.EqualTo("abc:7@hosted.lid"));
        }

        [Test]
        public void Decode_FbJid()
        {
            // FB_JID user(raw "abc") device(int16 = 7) server(token 3 = s.whatsapp.net)
            var node = Decode(Hex("00 f8 03 19 11 f6 fc 03 61 62 63 00 07 03"));
            Assert.That(node.attrs["to"], Is.EqualTo("abc:7@s.whatsapp.net"));
        }

        [Test]
        public void Decode_InteropJid_WithServer()
        {
            // INTEROP_JID user(raw "abc") device(int16 = 7) integrator(int16 = 9) server(token 3)
            var node = Decode(Hex("00 f8 03 19 11 f5 fc 03 61 62 63 00 07 00 09 03"));
            Assert.That(node.attrs["to"], Is.EqualTo("9-abc:7@s.whatsapp.net"));
        }

        [Test]
        public void Decode_InteropJid_WithoutServer_DefaultsToInterop()
        {
            // the frame ends right after the integrator: upstream falls back to the literal server "interop"
            var node = BufferReader.DecodeDecompressedBinaryNode(Hex("00 f8 02 19 f5 fc 03 61 62 63 00 07 00 09"));
            Assert.That(node, Is.Not.Null);
            Assert.That(node!.content, Is.EqualTo("9-abc:7@interop"));
        }

        [Test]
        public void Decode_InteropJid_ServerFollowedBySibling_StaysAligned()
        {
            // two attributes: to=INTEROP_JID(...) then type=get, so the byte after the integrator is a real server tag
            var node = Decode(Hex("00 f8 05 19 11 f5 fc 03 61 62 63 00 07 00 09 03 04 29"));
            Assert.That(node.attrs["to"], Is.EqualTo("9-abc:7@s.whatsapp.net"));
            Assert.That(node.attrs["type"], Is.EqualTo("get"));
        }

        [Test]
        public void JidDecode_DomainTypes()
        {
            Assert.That(BaileysCSharp.Core.Utils.JidUtils.JidDecode("1:2@hosted")!.DomainType, Is.EqualTo(128));
            Assert.That(BaileysCSharp.Core.Utils.JidUtils.JidDecode("1:2@hosted.lid")!.DomainType, Is.EqualTo(129));
            Assert.That(BaileysCSharp.Core.Utils.JidUtils.JidDecode("1:2@lid")!.DomainType, Is.EqualTo(1));
            Assert.That(BaileysCSharp.Core.Utils.JidUtils.JidDecode("1:2@s.whatsapp.net")!.DomainType, Is.EqualTo(0));
        }
    }
}
