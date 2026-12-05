using System.Buffers.Binary;
using System.Text;
using static BaileysCSharp.Core.WAM.WamConstants;

namespace BaileysCSharp.Core.WAM
{
    /// <summary>
    /// Baileys WAM/encode.ts, ported byte for byte.
    /// Values: null, integers (any CLR integer type), floating point (integer-valued doubles take the integer path, as in JS),
    /// bool (1/0), string. For props/globals typed as an enum, a string is resolved through the enum map (name to number)
    /// and an unknown name throws; upstream callers pass the number directly, which is also accepted.
    /// </summary>
    public static class WamEncoder
    {
        private static int GetHeaderBitLength(int key) => key < 256 ? 2 : 3;

        /// <summary>Encodes <paramref name="binaryInfo"/>; also (re)fills <see cref="BinaryInfo.Buffer"/> as upstream does.</summary>
        public static byte[] EncodeWAM(BinaryInfo binaryInfo)
        {
            binaryInfo.Buffer = new List<byte[]>();

            EncodeWAMHeader(binaryInfo);
            EncodeEvents(binaryInfo);

            return binaryInfo.Buffer.SelectMany(b => b).ToArray();
        }

        private static void EncodeWAMHeader(BinaryInfo binaryInfo)
        {
            if (binaryInfo.ProtocolVersion is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(binaryInfo), "WAM protocolVersion must fit a byte");
            if (binaryInfo.Sequence is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(binaryInfo), "WAM sequence must fit a UInt16");

            var header = new byte[8];
            Encoding.UTF8.GetBytes("WAM").CopyTo(header, 0);
            header[3] = (byte)binaryInfo.ProtocolVersion;
            header[4] = 1; // random flag
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(5), (ushort)binaryInfo.Sequence);
            header[7] = 0; // regular channel
            binaryInfo.Buffer.Add(header);
        }

        private static object? Normalize(object? value, WamType? type, string what)
        {
            if (value is bool b) return b ? 1L : 0L;
            if (value is string s && type?.Enum != null)
            {
                return type.Enum.TryGetValue(s, out var n)
                    ? n
                    : throw new ArgumentException($"'{s}' is not a value of the enum of {what}. Known: {string.Join(", ", type.Enum.Keys)}");
            }
            return value;
        }

        private static void EncodeGlobalAttributes(BinaryInfo binaryInfo, WamFields globals)
        {
            foreach (var (key, raw) in globals)
            {
                var def = GetGlobal(key);
                var value = Normalize(raw, def.Type, $"global '{key}'");
                binaryInfo.Buffer.Add(SerializeData(def.Id, value, FLAG_GLOBAL));
            }
        }

        private static void EncodeEvents(BinaryInfo binaryInfo)
        {
            foreach (var wamEvent in binaryInfo.Events)
            {
                EncodeGlobalAttributes(binaryInfo, wamEvent.Globals);
                var evt = GetEvent(wamEvent.Name);
                var props = wamEvent.Props;

                var extended = false;
                foreach (var (_, value) in props)
                {
                    extended |= value != null;
                }

                // upstream: the flag is FLAG_EVENT when any prop is set and FLAG_EVENT | FLAG_EXTENDED when none is (kept as is)
                var eventFlag = extended ? FLAG_EVENT : FLAG_EVENT | FLAG_EXTENDED;
                binaryInfo.Buffer.Add(SerializeData(evt.Id, -(long)evt.Weight, eventFlag));

                for (var i = 0; i < props.Count; i++)
                {
                    var (key, raw) = props[i];
                    if (!evt.Props.TryGetValue(key, out var prop))
                        throw new ArgumentException($"Unknown prop '{key}' for WAM event '{evt.Name}'");
                    extended = i < props.Count - 1;
                    var value = Normalize(raw, prop.Type, $"prop '{key}' of '{evt.Name}'");

                    var fieldFlag = extended ? FLAG_EVENT : FLAG_FIELD | FLAG_EXTENDED;
                    binaryInfo.Buffer.Add(SerializeData(prop.Id, value, fieldFlag));
                }
            }
        }

        private static bool TryAsInteger(object value, out long integer, out double number)
        {
            integer = 0;
            number = 0;
            switch (value)
            {
                case sbyte or byte or short or ushort or int or uint or long:
                    integer = Convert.ToInt64(value);
                    number = integer;
                    return true;
                case ulong u:
                    if (u <= long.MaxValue) { integer = (long)u; number = integer; return true; }
                    number = u;
                    return false;
                case float or double or decimal:
                    number = Convert.ToDouble(value);
                    // JS Number.isInteger: finite and without fraction. Beyond 2^53 every double is an integer too.
                    if (double.IsFinite(number) && Math.Floor(number) == number)
                    {
                        if (Math.Abs(number) < 9.2e18) { integer = (long)number; return true; }
                        return false; // far outside int32 anyway: written as a double, same bytes
                    }
                    return false;
                default:
                    throw new ArgumentException($"Unsupported WAM value type {value.GetType().Name}");
            }
        }

        internal static byte[] SerializeData(int key, object? value, int flag)
        {
            var headerLength = GetHeaderBitLength(key);
            byte[] buffer;
            var offset = 0;

            if (value == null)
            {
                if (flag == FLAG_GLOBAL)
                {
                    buffer = new byte[headerLength];
                    SerializeHeader(buffer, offset, key, flag);
                    return buffer;
                }
            }
            else if (value is string str)
            {
                var utf8 = Encoding.UTF8.GetBytes(str);
                var length = utf8.Length;
                if (length < 256)
                {
                    buffer = new byte[headerLength + 1 + length];
                    offset = SerializeHeader(buffer, offset, key, flag | (8 << 4));
                    buffer[offset++] = (byte)length;
                }
                else if (length < 65536)
                {
                    buffer = new byte[headerLength + 2 + length];
                    offset = SerializeHeader(buffer, offset, key, flag | (9 << 4));
                    BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset), (ushort)length);
                    offset += 2;
                }
                else
                {
                    buffer = new byte[headerLength + 4 + length];
                    offset = SerializeHeader(buffer, offset, key, flag | (10 << 4));
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), (uint)length);
                    offset += 4;
                }
                utf8.CopyTo(buffer, offset);
                return buffer;
            }
            else
            {
                if (TryAsInteger(value, out var v, out var number))
                {
                    if (v == 0 || v == 1)
                    {
                        buffer = new byte[headerLength];
                        SerializeHeader(buffer, offset, key, flag | (int)((v + 1) << 4));
                        return buffer;
                    }
                    if (-128 <= v && v < 128)
                    {
                        buffer = new byte[headerLength + 1];
                        offset = SerializeHeader(buffer, offset, key, flag | (3 << 4));
                        buffer[offset] = (byte)(sbyte)v;
                        return buffer;
                    }
                    if (-32768 <= v && v < 32768)
                    {
                        buffer = new byte[headerLength + 2];
                        offset = SerializeHeader(buffer, offset, key, flag | (4 << 4));
                        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset), (short)v);
                        return buffer;
                    }
                    if (-2147483648L <= v && v < 2147483648L)
                    {
                        buffer = new byte[headerLength + 4];
                        offset = SerializeHeader(buffer, offset, key, flag | (5 << 4));
                        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset), (int)v);
                        return buffer;
                    }
                }

                // beyond int32 or a fraction (also NaN and infinities): double
                buffer = new byte[headerLength + 8];
                offset = SerializeHeader(buffer, offset, key, flag | (7 << 4));
                BinaryPrimitives.WriteDoubleLittleEndian(buffer.AsSpan(offset), number);
                return buffer;
            }

            // upstream: throw 'missing' (a null value for anything but a global)
            throw new ArgumentException($"WAM field {key} has a null value, which is only valid for globals");
        }

        private static int SerializeHeader(byte[] buffer, int offset, int key, int flag)
        {
            if (key < 256)
            {
                buffer[offset++] = (byte)flag;
                buffer[offset++] = (byte)key;
            }
            else
            {
                if (key > 65535) throw new ArgumentOutOfRangeException(nameof(key), "WAM key must fit a UInt16");
                buffer[offset++] = (byte)(flag | FLAG_BYTE);
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset), (ushort)key);
                offset += 2;
            }
            return offset;
        }
    }
}
