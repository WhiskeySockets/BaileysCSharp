using BaileysCSharp.Core.WABinary;
using System.IO.Compression;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.WABinary
{
    /// <summary>
    /// WhatsApp binary node codec. Expected bytes are assembled by hand from the wire format used by Baileys
    /// (WABinary/encode.ts: list tags, BINARY_8/20/32 lengths, JID_PAIR/AD_JID, packed nibble/hex strings) and from
    /// the single-byte token dictionary shipped in Constants (iq=25, to=17, type=4, id=8, xmlns=22, get=41, s.whatsapp.net=3).
    /// The leading 0x00 is the frame flag byte (bit 2 = zlib-compressed).
    /// </summary>
    public class BinaryNodeCodecTests
    {
        private static byte[] Encode(BinaryNode node) => BufferWriter.EncodeBinaryNode(node).ToByteArray();
        private static BinaryNode Decode(byte[] frame) => BufferReader.DecodeDecompressedBinaryNode(frame)!;
        private static BinaryNode RoundTrip(BinaryNode node) => Decode(Encode(node));

        private static BinaryNode Node(string tag, Dictionary<string, string>? attrs = null, object? content = null)
        {
            var node = new BinaryNode(tag);
            if (attrs != null) node.attrs = attrs;
            if (content != null) node.content = content;
            return node;
        }

        // ------------------------------------------------------------------ token table sanity

        [Test]
        public void TokenDictionary_HasExpectedLayout()
        {
            Assert.That(Constants.SINGLE_BYTE_TOKENS, Has.Length.EqualTo(236));
            Assert.That(Constants.DOUBLE_BYTE_TOKENS, Has.Length.EqualTo(4));
            Assert.That(Constants.DOUBLE_BYTE_TOKENS.All(d => d.Length == 256), Is.True);
            Assert.That(Constants.SINGLE_BYTE_TOKENS[3], Is.EqualTo("s.whatsapp.net"));
            Assert.That(Constants.SINGLE_BYTE_TOKENS[4], Is.EqualTo("type"));
            Assert.That(Constants.SINGLE_BYTE_TOKENS[8], Is.EqualTo("id"));
            Assert.That(Constants.SINGLE_BYTE_TOKENS[17], Is.EqualTo("to"));
            Assert.That(Constants.SINGLE_BYTE_TOKENS[25], Is.EqualTo("iq"));
            Assert.That(Constants.TAGS.LIST_8, Is.EqualTo(248));
            Assert.That(Constants.TAGS.JID_PAIR, Is.EqualTo(250));
            Assert.That(Constants.TAGS.AD_JID, Is.EqualTo(247));
            Assert.That(Constants.TAGS.NIBBLE_8, Is.EqualTo(255));
            Assert.That(Constants.TAGS.HEX_8, Is.EqualTo(251));
        }

        [Test]
        public void TokenMap_IsConsistentWithTables()
        {
            for (var i = 1; i < Constants.SINGLE_BYTE_TOKENS.Length; i++)
            {
                var token = Constants.SINGLE_BYTE_TOKENS[i];
                if (string.IsNullOrEmpty(token)) continue;
                Assert.That(Constants.TOKEN_MAP.ContainsKey(token), Is.True, token);
            }
            var (dict, index) = (Constants.TOKEN_MAP[Constants.DOUBLE_BYTE_TOKENS[2][7]]["dict"], Constants.TOKEN_MAP[Constants.DOUBLE_BYTE_TOKENS[2][7]]["index"]);
            Assert.That((dict, index), Is.EqualTo((2, 7)));
        }

        // ------------------------------------------------------------------ exact wire bytes

        [Test]
        public void Encode_EmptyNode()
        {
            Assert.That(Encode(new BinaryNode("iq")), Is.EqualTo(Hex("00 f8 01 19")));
        }

        [Test]
        public void Encode_AttributesUseTokens()
        {
            var node = Node("iq", new() { ["type"] = "get" });
            // list(3) iq type get
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 03 19 04 29")));
        }

        [Test]
        public void Encode_BinaryContent_Binary8()
        {
            var node = Node("iq", content: new byte[] { 1, 2, 3 });
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 02 19 fc 03 01 02 03")));
        }

        [Test]
        public void Encode_EmptyBinaryContent()
        {
            var node = Node("iq", content: Array.Empty<byte>());
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 02 19 fc 00")));
            Assert.That(Decode(Encode(node)).content, Is.EqualTo(Array.Empty<byte>()));
        }

        [Test]
        public void Encode_Children()
        {
            var node = new BinaryNode("iq", new BinaryNode("to"));
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 02 19 f8 01 f8 01 11")));
        }

        [Test]
        public void Encode_EmptyChildrenArray_UsesListEmpty()
        {
            var node = new BinaryNode("iq", Array.Empty<BinaryNode>());
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 02 19 00")));
        }

        [Test]
        public void Encode_UserJid_IsJidPairWithPackedUser()
        {
            var node = Node("iq", new() { ["to"] = "27665245067@s.whatsapp.net" });
            // to = JID_PAIR, nibble(11 digits: 0x86), s.whatsapp.net token
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 03 19 11 fa ff 86 27 66 52 45 06 7f 03")));
        }

        [Test]
        public void Encode_ServerOnlyJid_UsesEmptyUser()
        {
            var node = Node("iq", new() { ["to"] = "@s.whatsapp.net" });
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 03 19 11 fa 00 03")));
        }

        [Test]
        public void Encode_GroupJid()
        {
            var node = Node("iq", new() { ["to"] = "120363264521029662@g.us" });
            // 18 digits -> 9 packed bytes; g.us is token 28 (0x1c)
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 03 19 11 fa ff 09 12 03 63 26 45 21 02 96 62 1c")));
        }

        [Test]
        public void Encode_DeviceJid_UsesAdJid()
        {
            var node = Node("iq", new() { ["to"] = "27665245067:12@s.whatsapp.net" });
            // AD_JID, domain type 0, device 12, user
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 03 19 11 f7 00 0c ff 86 27 66 52 45 06 7f")));
        }

        [Test]
        public void Encode_LidDeviceJid_UsesDomainType1()
        {
            var node = Node("iq", new() { ["to"] = "123:5@lid" });
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 03 19 11 f7 01 05 ff 82 12 3f")));
        }

        [Test]
        public void Encode_PackedNibbleString_OddAndEven()
        {
            // odd length: high bit of the length byte set, last nibble padded with 0xf
            Assert.That(Encode(Node("iq", new() { ["id"] = "46858.8451-10" })),
                Is.EqualTo(Hex("00 f8 03 19 08 ff 87 46 85 8b 84 51 a1 0f")));
            // even length
            Assert.That(Encode(Node("iq", new() { ["id"] = "1234" })),
                Is.EqualTo(Hex("00 f8 03 19 08 ff 02 12 34")));
        }

        [Test]
        public void Encode_PackedHexString_OddEvenAndCase()
        {
            Assert.That(Encode(Node("iq", new() { ["id"] = "DEADBEEF" })),
                Is.EqualTo(Hex("00 f8 03 19 08 fb 04 de ad be ef")));
            Assert.That(Encode(Node("iq", new() { ["id"] = "deadbeef" })),
                Is.EqualTo(Hex("00 f8 03 19 08 fb 04 de ad be ef")), "lower case hex packs identically");
            Assert.That(Encode(Node("iq", new() { ["id"] = "ABC" })),
                Is.EqualTo(Hex("00 f8 03 19 08 fb 82 ab cf")));
        }

        [Test]
        public void Encode_PackedStringLimit_127Chars()
        {
            var packable = new string('7', 127);
            var bytes = Encode(Node("iq", new() { ["id"] = packable }));
            Assert.That(bytes[5], Is.EqualTo(255), "127 digits are still nibble packed");
            Assert.That(bytes[6], Is.EqualTo(0xC0), "64 bytes with the odd flag");

            var tooLong = new string('7', 128);
            bytes = Encode(Node("iq", new() { ["id"] = tooLong }));
            Assert.That(bytes[5], Is.EqualTo(252), "128 digits fall back to a raw BINARY_8 string");
            Assert.That(bytes[6], Is.EqualTo(128));
        }

        [Test]
        public void Encode_RawStringAttribute_Binary8()
        {
            var bytes = Encode(Node("iq", new() { ["id"] = "hello world" }));
            Assert.That(bytes, Is.EqualTo(Hex("00 f8 03 19 08 fc 0b") .Concat(Utf8("hello world")).ToArray()));
        }

        [Test]
        public void Encode_ContentLengths_PickTheRightLengthTag()
        {
            static byte[] Header(int length)
            {
                var bytes = Encode(Node("iq", content: new byte[length]));
                return bytes[..9];
            }

            Assert.That(Header(255)[4..6], Is.EqualTo(Hex("fc ff")));
            Assert.That(Header(256)[4..8], Is.EqualTo(Hex("fd 00 01 00")));
            Assert.That(Header(65536 + 10)[4..8], Is.EqualTo(Hex("fd 01 00 0a")));
            Assert.That(Header((1 << 20) - 1)[4..8], Is.EqualTo(Hex("fd 0f ff ff")));
            Assert.That(Header(1 << 20)[4..9], Is.EqualTo(Hex("fe 00 10 00 00")));
            Assert.That(Header((1 << 20) + 5)[4..9], Is.EqualTo(Hex("fe 00 10 00 05")));
        }

        [Test]
        public void Encode_MoreThan255Children_UsesList16()
        {
            var children = Enumerable.Range(0, 300).Select(_ => new BinaryNode("to")).ToArray();
            var bytes = Encode(new BinaryNode("iq", children));
            // list(2) iq, list16(300 = 0x012c), then 300 x [f8 01 0e]
            Assert.That(bytes[..7], Is.EqualTo(Hex("00 f8 02 19 f9 01 2c")));
            Assert.That(bytes, Has.Length.EqualTo(7 + 300 * 3));
        }

        [Test]
        public void Encode_EmptyKeyAttributesAreSkipped()
        {
            var node = Node("iq", new() { [""] = "ignored", ["type"] = "get" });
            Assert.That(Encode(node), Is.EqualTo(Hex("00 f8 03 19 04 29")));
        }

        // ------------------------------------------------------------------ round trips

        [Test]
        public void RoundTrip_AttributesChildrenAndJids()
        {
            var node = new BinaryNode("iq", new BinaryNode[]
            {
                new("usync")
                {
                    attrs = { ["sid"] = "46858.8451-9", ["mode"] = "query", ["last"] = "true" },
                    content = new[]
                    {
                        new BinaryNode("user") { attrs = { ["jid"] = "27665245067@s.whatsapp.net" } },
                        new BinaryNode("user") { attrs = { ["jid"] = "120363264521029662@g.us" } },
                        new BinaryNode("user") { attrs = { ["jid"] = "27665245067:12@s.whatsapp.net" } },
                        new BinaryNode("user") { attrs = { ["jid"] = "123:5@lid" } },
                    }
                }
            });
            node.attrs["to"] = "@s.whatsapp.net";
            node.attrs["type"] = "get";

            var decoded = RoundTrip(node);

            Assert.That(decoded.tag, Is.EqualTo("iq"));
            Assert.That(decoded.attrs, Is.EqualTo(node.attrs));
            var usync = ((BinaryNode[])decoded.content!)[0];
            Assert.That(usync.attrs, Is.EqualTo(new Dictionary<string, string> { ["sid"] = "46858.8451-9", ["mode"] = "query", ["last"] = "true" }));
            var jids = ((BinaryNode[])usync.content!).Select(u => u.attrs["jid"]).ToArray();
            Assert.That(jids, Is.EqualTo(new[]
            {
                "27665245067@s.whatsapp.net", "120363264521029662@g.us", "27665245067:12@s.whatsapp.net", "123:5@lid"
            }));
        }

        [TestCase("27665245067@s.whatsapp.net")]
        [TestCase("@s.whatsapp.net")]
        [TestCase("120363264521029662@g.us")]
        [TestCase("123@lid")]
        [TestCase("123:5@lid")]
        [TestCase("27665245067:99@s.whatsapp.net")]
        [TestCase("status@broadcast")]
        public void RoundTrip_Jid(string jid)
        {
            var decoded = RoundTrip(Node("iq", new() { ["to"] = jid }));
            Assert.That(decoded.attrs["to"], Is.EqualTo(jid));
        }

        [Test]
        public void RoundTrip_DeviceZeroJid_IsNormalisedToUserJid()
        {
            // Same as Baileys: jidEncode drops device 0.
            var decoded = RoundTrip(Node("iq", new() { ["to"] = "123:0@s.whatsapp.net" }));
            Assert.That(decoded.attrs["to"], Is.EqualTo("123@s.whatsapp.net"));
        }

        [TestCase("")]
        [TestCase("0")]
        [TestCase("46858.8451-10")]
        [TestCase("-.-.")]
        [TestCase("DEADBEEF0")]
        [TestCase("hello world")]
        [TestCase("h\u00e9llo \u2713 \U0001F600")]
        [TestCase("not a jid@@")]
        public void RoundTrip_StringValues(string value)
        {
            var decoded = RoundTrip(Node("iq", new() { ["id"] = value }));
            Assert.That(decoded.attrs["id"], Is.EqualTo(value));
        }

        [Test]
        public void RoundTrip_LowerCaseHex_DecodesAsUpperCase()
        {
            // Same lossy behaviour as Baileys (unpackHex yields upper case).
            Assert.That(RoundTrip(Node("iq", new() { ["id"] = "cafebabe" })).attrs["id"], Is.EqualTo("CAFEBABE"));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(255)]
        [TestCase(256)]
        [TestCase(65535)]
        [TestCase(65536)]
        [TestCase(70_000)]
        [TestCase((1 << 20) - 1)]
        [TestCase(1 << 20)]
        [TestCase((1 << 20) + 17)]
        [TestCase(3 * (1 << 20))]
        public void RoundTrip_BinaryContent_AllLengthClasses(int length)
        {
            var payload = Pattern(length, seed: length);
            var decoded = RoundTrip(Node("message", new() { ["id"] = "ABCD" }, payload));
            Assert.That(decoded.content, Is.EqualTo(payload));
            Assert.That(decoded.attrs["id"], Is.EqualTo("ABCD"));
        }

        [TestCase(300)]
        [TestCase(70_000)]
        public void RoundTrip_LongRawStringAttribute(int length)
        {
            var value = new string('x', length);
            Assert.That(RoundTrip(Node("iq", new() { ["id"] = value })).attrs["id"], Is.EqualTo(value));
        }

        [Test]
        public void RoundTrip_ManyChildren_List16()
        {
            var children = Enumerable.Range(0, 1000)
                .Select(i => new BinaryNode("user") { attrs = { ["jid"] = $"{27000000000L + i}@s.whatsapp.net" } })
                .ToArray();
            var decoded = (BinaryNode[])RoundTrip(new BinaryNode("list", children)).content!;
            Assert.That(decoded, Has.Length.EqualTo(1000));
            Assert.That(decoded[999].attrs["jid"], Is.EqualTo("27000000999@s.whatsapp.net"));
        }

        [Test]
        public void RoundTrip_DeeplyNested()
        {
            var node = new BinaryNode("leaf") { content = new byte[] { 9, 9 } };
            for (var i = 0; i < 50; i++) node = new BinaryNode("iq", node);
            var decoded = node;
            var current = RoundTrip(node);
            for (var i = 0; i < 50; i++)
            {
                Assert.That(current.tag, Is.EqualTo("iq"));
                current = ((BinaryNode[])current.content!)[0];
            }
            Assert.That(current.content, Is.EqualTo(new byte[] { 9, 9 }));
        }

        [Test]
        public void RoundTrip_DoubleByteToken()
        {
            var token = Constants.DOUBLE_BYTE_TOKENS[1][2];
            var bytes = Encode(Node("iq", new() { ["id"] = token }));
            Assert.That(bytes[5], Is.EqualTo((byte)(Constants.TAGS.DICTIONARY_0 + 1)));
            Assert.That(bytes[6], Is.EqualTo(2));
            Assert.That(Decode(bytes).attrs["id"], Is.EqualTo(token));
        }

        [Test]
        public void RoundTrip_SiblingsAfterBinaryContent_StayAligned()
        {
            var node = new BinaryNode("iq", new BinaryNode[]
            {
                new("sibling-a") { content = new byte[300] },
                new("sibling-b") { content = new byte[] { 1 } },
                new("sibling-c") { attrs = { ["id"] = "42" } },
            });
            var children = (BinaryNode[])RoundTrip(node).content!;
            Assert.That(children.Select(c => c.tag), Is.EqualTo(new[] { "sibling-a", "sibling-b", "sibling-c" }));
            Assert.That(children[2].attrs["id"], Is.EqualTo("42"));
        }

        // ------------------------------------------------------------------ framing / compression / captured traffic

        [Test]
        public void Decode_CompressedFrame_Inflates()
        {
            var node = new BinaryNode("iq", new BinaryNode("to")) { attrs = { ["type"] = "get" } };
            var plain = Encode(node);

            using var compressed = new MemoryStream();
            compressed.WriteByte(2); // flag: zlib compressed
            using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(plain, 1, plain.Length - 1);

            var decoded = Decode(compressed.ToArray());
            Assert.That(decoded.tag, Is.EqualTo("iq"));
            Assert.That(decoded.attrs["type"], Is.EqualTo("get"));
            Assert.That(((BinaryNode[])decoded.content!)[0].tag, Is.EqualTo("to"));
        }

        [Test]
        public void Decode_Garbage_ReturnsNull()
        {
            // Current behaviour: decode errors are swallowed and surface as null.
            Assert.That(BufferReader.DecodeDecompressedBinaryNode(Hex("00 f8 05")), Is.Null);
            Assert.That(BufferReader.DecodeDecompressedBinaryNode(Hex("00 f8 02 1e fc 10 01")), Is.Null, "truncated binary content");
        }

        [Test]
        public void CapturedPairSuccessFrame_ReEncodesToIdenticalBytes()
        {
            // Real frame captured from a WhatsApp session (iq result carrying a pair-device-sign child), transcoded from the v2 token dictionary to the v3 dictionary. decode -> encode must reproduce it exactly.
            var frame = Convert.FromBase64String("APgIGRH6AAMEFAj/hTCIKJVv+AH4AvwQcGFpci1kZXZpY2Utc2lnbvgB+ATmUO6u/JgKEgj9/uewAhD4h7itBhgpIAAoABpApzrqAU8tQpwaIFVQeg5azu2ZEbAtsNiJlJzEi7MDq1A61gTkVWy6MRrKbiiw6JCG1F0t/PP6BI6kM8hqzQD5BSJAtHkqkFvLxlN78cHNCqZ8UYHC9ZS4xol5fyU5srBbmaPxHULG/MDtyRueqZYel6VN1uCf19HZvkYER2TUlPxUgw==");
            var node = Decode(frame);

            Assert.That(node.tag, Is.EqualTo("iq"));
            Assert.That(node.attrs["type"], Is.EqualTo("result"));
            Assert.That(Encode(node), Is.EqualTo(frame));
        }

        [Test]
        public void IqUsyncQuery_MatchesBaileysCapture()
        {
            // The usync device query captured from Baileys (JSON form in the legacy test), built node by node.
            static BinaryNode User(string jid) => new("user") { attrs = { ["jid"] = jid } };

            var iq = new BinaryNode("iq")
            {
                attrs = { ["to"] = "@s.whatsapp.net", ["type"] = "get", ["xmlns"] = "usync", ["id"] = "46858.8451-10" },
                content = new[]
                {
                    new BinaryNode("usync")
                    {
                        attrs = { ["sid"] = "46858.8451-9", ["mode"] = "query", ["last"] = "true", ["index"] = "0", ["context"] = "message" },
                        content = new[]
                        {
                            new BinaryNode("query") { content = new[] { new BinaryNode("devices") { attrs = { ["version"] = "2" } } } },
                            new BinaryNode("list") { content = new[] { User("27665245067@s.whatsapp.net"), User("27797798179@s.whatsapp.net") } }
                        }
                    }
                }
            };

            Assert.That(Convert.ToBase64String(Encode(iq)), Is.EqualTo("APgKGRH6AAMEKRZ5CP+HRoWLhFGhD/gB+Ax5/ANzaWT/BkaFi4RRqWptYZuPLX0T+AL4Am34AfgDD1RF+AJx+AL4Aw4M+v+GJ2ZSRQZ/A/gDDgz6/4YneXeYF58D"));
        }

        // ------------------------------------------------------------------ known gaps vs Baileys

        [Test, Ignore("Known bug: BufferReader has no default case in the content switch, so string content (written by BufferWriter via WriteString) is dropped on decode. Baileys decodes it with readString(tag).")]
        public void StringContent_RoundTrips()
        {
            var decoded = RoundTrip(Node("iq", content: "hello"));
            Assert.That(decoded.content, Is.EqualTo("hello"));
        }

        [Test, Ignore("Known bug: BufferWriter counts attributes with null values in the list size but writes neither key nor value, producing a malformed node. Baileys filters undefined/null attrs first.")]
        public void NullAttributeValue_IsSkippedCleanly()
        {
            var node = Node("iq", new() { ["type"] = "get" });
            node.attrs["id"] = null!;
            var decoded = RoundTrip(node);
            Assert.That(decoded.attrs, Is.EqualTo(new Dictionary<string, string> { ["type"] = "get" }));
        }
    }
}
