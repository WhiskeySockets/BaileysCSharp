using System.Security.Cryptography;
using System.Text;
using BaileysCSharp.Core.WABinary;
using Proto;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Reporting token (Baileys <c>reporting-utils.ts</c>): an HMAC over the reportable fields of the encoded message, derived from the
    /// message secret, so WhatsApp can verify a user report of the message without the content being revealed.
    /// </summary>
    public static class ReportingUtils
    {
        /// <summary>A reportable protobuf field: number, whether the whole message body is kept (<c>m</c>) and the kept sub fields (<c>s</c>).</summary>
        internal sealed record ReportingField(int F, bool M = false, ReportingField[]? S = null);

        private sealed class CompiledField
        {
            public bool M;
            public Dictionary<int, CompiledField>? Children;
        }

        private const string EncSecretReportToken = "Report Token";

        private static ReportingField[] Pair21_22 => [new(21), new(22)];
        private static ReportingField Fld17 => new(17, S: Pair21_22);

        private static readonly ReportingField[] ReportingFields = BuildFields();

        private static ReportingField[] BuildFields()
        {
            ReportingField[] media = [new(2), new(3, S: [new(1), new(2)]), new(5, S: [new(21), new(22)]), new(8, S: [new(1), new(2)])];
            return
            [
                new(1),
                new(3, S: [new(2), new(3), new(8), new(11), Fld17, new(25)]),
                new(4, S: [new(1), new(16), Fld17]),
                new(5, S: [new(3), new(4), new(5), new(16), Fld17]),
                new(6, S: [new(1), Fld17, new(30)]),
                new(7, S: [new(2), new(7), new(10), Fld17, new(20)]),
                new(8, S: [new(2), new(7), new(9), Fld17, new(21)]),
                new(9, S: [new(2), new(6), new(7), new(13), Fld17, new(20)]),
                new(12, S: [new(1), new(2), new(14, M: true), new(15)]),
                new(18, S: [new(6), new(16), Fld17]),
                new(26, S: [new(4), new(5), new(8), new(13), Fld17]),
                new(28, S: [new(1), new(2), new(4), new(5), new(6), new(7, S: [new(21), new(22)])]),
                new(37, S: [new(1, M: true)]),
                new(49, S: media),
                new(53, S: [new(1, M: true)]),
                new(55, S: [new(1, M: true)]),
                new(58, S: [new(1, M: true)]),
                new(59, S: [new(1, M: true)]),
                new(60, S: media),
                new(64, S: media),
                new(66, S: [new(2), new(6), new(7), new(13), Fld17, new(20)]),
                new(74, S: [new(1, M: true)]),
                new(87, S: [new(1, M: true)]),
                new(88, S: [new(1), new(2, S: [new(1)]), new(3, S: [new(21), new(22)])]),
                new(92, S: [new(1, M: true)]),
                new(93, S: [new(1, M: true)]),
                new(94, S: [new(1, M: true)]),
            ];
        }

        private static readonly Dictionary<int, CompiledField> Compiled = Compile(ReportingFields);
        private static readonly Dictionary<int, CompiledField> EmptyMap = new();

        private static Dictionary<int, CompiledField> Compile(IEnumerable<ReportingField> fields)
        {
            var map = new Dictionary<int, CompiledField>();
            foreach (var f in fields)
            {
                map[f.F] = new CompiledField { M = f.M, Children = f.S != null ? Compile(f.S) : null };
            }
            return map;
        }

        /// <summary>Baileys <c>shouldIncludeReportingToken</c>: not for reactions, encrypted event responses and poll votes.</summary>
        public static bool ShouldIncludeReportingToken(Message message)
            => message.ReactionMessage == null && message.EncReactionMessage == null
               && message.EncEventResponseMessage == null && message.PollUpdateMessage == null;

        private static byte[] GenerateMsgSecretKey(string modificationType, string origMsgId, string origMsgSender, string modificationSender, byte[] origMsgSecret)
        {
            var info = Encoding.UTF8.GetBytes(origMsgId + origMsgSender + modificationSender + modificationType);
            // HKDF-SHA256, empty salt (zeros), 32 bytes
            return CryptoUtils.HKDF(origMsgSecret, 32, new byte[32], info);
        }

        private readonly record struct VarintResult(int Value, int Bytes, bool Ok);

        private static VarintResult DecodeVarint(byte[] buffer, int offset, int end)
        {
            var value = 0;
            var bytes = 0;
            var shift = 0;
            while (offset + bytes < end)
            {
                var current = buffer[offset + bytes];
                value |= (current & 0x7f) << shift; // 32-bit, like the JS reference
                bytes++;
                if ((current & 0x80) == 0) return new VarintResult(value, bytes, true);
                shift += 7;
                if (shift > 35) return new VarintResult(0, 0, false);
            }
            return new VarintResult(0, 0, false);
        }

        private static byte[] EncodeVarint(int value)
        {
            var parts = new List<byte>();
            var remaining = (uint)value;
            while (remaining > 0x7f)
            {
                parts.Add((byte)((remaining & 0x7f) | 0x80));
                remaining >>= 7;
            }
            parts.Add((byte)remaining);
            return parts.ToArray();
        }

        /// <summary>Keeps only the configured fields of an encoded message, sorted by field number; null on malformed input.</summary>
        private static byte[]? ExtractContent(byte[] data, int start, int end, Dictionary<int, CompiledField> cfg)
        {
            var output = new List<(int Num, byte[] Bytes)>();
            var i = start;

            while (i < end)
            {
                var tag = DecodeVarint(data, i, end);
                if (!tag.Ok) return null;

                var fieldNum = tag.Value >> 3;
                var wireType = tag.Value & 0x7;
                var fieldStart = i;
                i += tag.Bytes;
                cfg.TryGetValue(fieldNum, out var fieldCfg);

                if (wireType is 0 or 1 or 5)
                {
                    int fieldEnd;
                    if (wireType == 0)
                    {
                        var v = DecodeVarint(data, i, end);
                        if (!v.Ok) return null;
                        fieldEnd = i + v.Bytes;
                    }
                    else
                    {
                        fieldEnd = i + (wireType == 1 ? 8 : 4);
                    }

                    if (fieldEnd > end) return null;
                    if (fieldCfg != null) output.Add((fieldNum, data[fieldStart..fieldEnd]));
                    i = fieldEnd;
                    continue;
                }

                if (wireType == 2)
                {
                    var len = DecodeVarint(data, i, end);
                    if (!len.Ok) return null;

                    var valStart = i + len.Bytes;
                    var valEnd = valStart + len.Value;
                    if (valEnd > end || valEnd < valStart) return null;

                    if (fieldCfg == null)
                    {
                        i = valEnd;
                        continue;
                    }

                    if (fieldCfg.M || fieldCfg.Children != null)
                    {
                        var sub = ExtractContent(data, valStart, valEnd, fieldCfg.Children ?? EmptyMap);
                        if (sub == null) return null;
                        if (sub.Length > 0)
                        {
                            output.Add((fieldNum, EncodeVarint(tag.Value).Concat(EncodeVarint(sub.Length)).Concat(sub).ToArray()));
                        }
                        i = valEnd;
                        continue;
                    }

                    output.Add((fieldNum, data[fieldStart..valEnd]));
                    i = valEnd;
                    continue;
                }

                return null; // groups / unknown wire types
            }

            if (output.Count == 0) return [];

            // stable sort by field number (JS Array.sort is stable)
            return output.Select((f, idx) => (f, idx)).OrderBy(x => x.f.Num).ThenBy(x => x.idx).SelectMany(x => x.f.Bytes).ToArray();
        }

        /// <summary>Baileys <c>getReportingTokenContent</c>: the reporting token content of an encoded <c>Message</c>, or null when it has none (version 2 fields).</summary>
        public static byte[]? GetReportingTokenContent(byte[] messageBytes)
        {
            var content = ExtractContent(messageBytes, 0, messageBytes.Length, Compiled);
            return content is { Length: > 0 } ? content : null;
        }

        /// <summary>Baileys <c>getReportingTokenKey</c>: HKDF(messageSecret, stanzaId + senderJid + remoteJid + "Report Token"), <c>WAWebReportingTokenUtils.genReportingTokenKeyFromMessageSecret</c>.</summary>
        public static byte[] GetReportingTokenKey(byte[] messageSecret, string stanzaId, string senderJid, string remoteJid)
            => GenerateMsgSecretKey(EncSecretReportToken, stanzaId, senderJid, remoteJid, messageSecret);

        /// <summary>Reporting token content (the filtered encoding) of an encoded message, exposed for tests.</summary>
        internal static byte[]? ExtractReportingTokenContent(byte[] msgProtobuf) => ExtractContent(msgProtobuf, 0, msgProtobuf.Length, Compiled);

        /// <summary>
        /// Baileys <c>getMessageReportingToken</c>: the <c>&lt;reporting&gt;&lt;reporting_token v="2"/&gt;</c> node for an encoded message, or null
        /// when the message has no secret / id or no reportable content.
        /// </summary>
        public static BinaryNode? GetMessageReportingToken(byte[] msgProtobuf, Message message, MessageKey key)
        {
            var msgSecret = message.MessageContextInfo?.MessageSecret;
            if (msgSecret == null || msgSecret.Length == 0 || string.IsNullOrEmpty(key.Id)) return null;

            var from = key.FromMe ? key.RemoteJid : (!string.IsNullOrEmpty(key.Participant) ? key.Participant : key.RemoteJid);
            var to = key.FromMe ? (!string.IsNullOrEmpty(key.Participant) ? key.Participant : key.RemoteJid) : key.RemoteJid;

            var reportingSecret = GenerateMsgSecretKey(EncSecretReportToken, key.Id, from, to, msgSecret.ToByteArray());

            var content = ExtractReportingTokenContent(msgProtobuf);
            if (content == null || content.Length == 0) return null;

            using var hmac = new HMACSHA256(reportingSecret);
            var token = hmac.ComputeHash(content)[..16];

            return new BinaryNode("reporting",
                new BinaryNode("reporting_token", token) { attrs = { ["v"] = "2" } });
        }
    }
}
