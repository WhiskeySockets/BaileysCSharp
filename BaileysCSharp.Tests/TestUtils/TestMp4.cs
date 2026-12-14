using System.Buffers.Binary;

namespace BaileysCSharp.Tests.TestUtils
{
    /// <summary>Builds minimal MP4 files box by box, with only the fields the metadata reader looks at filled in (upstream <c>TestUtils/mp4.ts</c>).</summary>
    internal static class TestMp4
    {
        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        public static byte[] Box(string type, params byte[][] children)
        {
            var payload = Concat(children);
            var header = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(8 + payload.Length));
            TestAudio.Latin1(type).CopyTo(header, 4);
            return Concat(header, payload);
        }

        /// <summary>A box whose size is written in the 64-bit largesize field.</summary>
        public static byte[] LargeBox(string type, byte[] payload)
        {
            var header = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(header, 1);
            TestAudio.Latin1(type).CopyTo(header, 4);
            BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(8), (ulong)(16 + payload.Length));
            return Concat(header, payload);
        }

        /// <summary>version 0 or 1 pick the layout; any other value is written with the v0 layout.</summary>
        public static byte[] Mvhd(uint timescale, long duration, byte version = 0)
        {
            var data = new byte[version == 1 ? 112 : 100];
            data[0] = version;
            if (version == 1)
            {
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20), timescale);
                BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(24), (ulong)duration);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12), timescale);
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), (uint)duration);
            }

            return Box("mvhd", data);
        }

        private static readonly int[] IdentityMatrix = [0x10000, 0, 0, 0, 0x10000, 0, 0, 0, 0x40000000];
        public static readonly int[] Rotate90Matrix = [0, 0x10000, 0, -0x10000, 0, 0, 0, 0, 0x40000000];

        public static byte[] Tkhd(uint width, uint height, byte version = 0, int[]? matrix = null)
        {
            var data = new byte[version == 1 ? 96 : 84];
            data[0] = version;
            var matrixOffset = version == 1 ? 52 : 40;
            var values = matrix ?? IdentityMatrix;
            for (var i = 0; i < values.Length; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(matrixOffset + i * 4), values[i]);
            }

            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(matrixOffset + 36), width * 0x10000);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(matrixOffset + 40), height * 0x10000);
            return Box("tkhd", data);
        }

        public static byte[] Hdlr(string handlerType)
        {
            var data = new byte[25];
            TestAudio.Latin1(handlerType).CopyTo(data, 8);
            return Box("hdlr", data);
        }

        public static byte[] Trak(byte[] header, string handlerType) => Box("trak", header, Box("mdia", Hdlr(handlerType)));

        public static byte[] Ftyp() => Box("ftyp", TestAudio.Latin1("isom\0\0\u0002\0isomiso2avc1mp41"));

        /// <summary>A full box: version, 24-bit flags, then the fields.</summary>
        public static byte[] FullBox(string type, byte version, int flags, params byte[][] fields)
        {
            var header = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(flags & 0xffffff));
            header[0] = version;
            return Box(type, [header, .. fields]);
        }

        private static byte[] U32(params long[] values)
        {
            var data = new byte[values.Length * 4];
            for (var i = 0; i < values.Length; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(i * 4), unchecked((uint)values[i]));
            }

            return data;
        }

        private static byte[] U64(long value)
        {
            var data = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(data, (ulong)value);
            return data;
        }

        /// <summary>mdhd shares mvhd's layout up to the duration.</summary>
        public static byte[] Mdhd(uint timescale, long duration, byte version = 0)
            => version == 1
                ? FullBox("mdhd", 1, 0, U64(0), U64(0), U32(timescale), U64(duration), U32(0))
                : FullBox("mdhd", 0, 0, U32(0, 0, timescale, duration, 0));

        /// <summary>An edit list; each entry is (segment duration in the movie's timescale, media time).</summary>
        public static byte[] Elst((long Duration, long MediaTime)[] entries, uint? count = null, byte version = 0)
            => Box("edts", FullBox("elst", version, 0,
                [U32(count ?? (uint)entries.Length), .. entries.Select(entry => version == 1
                    ? Concat(U64(entry.Duration), U64(entry.MediaTime < 0 ? 0 : entry.MediaTime), U32(0x10000))
                    : U32(entry.Duration, entry.MediaTime, 0x10000))]));

        /// <summary>A track header carrying only the track ID.</summary>
        public static byte[] TrackIdTkhd(uint trackId) => FullBox("tkhd", 0, 0, U32(0, 0, trackId, 0, 0));

        /// <summary>An audio track: tkhd, optional edit list, then mdia with mdhd and a 'soun' handler.</summary>
        public static byte[] SoundTrak(uint trackId = 1, byte[]? media = null, byte[]? edits = null)
        {
            var mdia = media != null ? Box("mdia", media, Hdlr("soun")) : Box("mdia", Hdlr("soun"));
            return edits != null ? Box("trak", TrackIdTkhd(trackId), edits, mdia) : Box("trak", TrackIdTkhd(trackId), mdia);
        }

        /// <summary>The declared length of a fragmented movie.</summary>
        public static byte[] Mehd(long duration) => FullBox("mehd", 0, 0, U32(duration));

        public static byte[] Trex(uint trackId, uint defaultSampleDuration) => FullBox("trex", 0, 0, U32(trackId, 1, defaultSampleDuration, 0, 0));

        /// <summary>A movie fragment of one track; <paramref name="durations"/> gives each sample's duration, else <paramref name="count"/> samples use the default.</summary>
        public static byte[] Moof(uint trackId = 1, uint? defaultDuration = null, uint[]? durations = null, uint? count = null, uint? declaredCount = null)
        {
            var samples = count ?? (uint)(durations?.Length ?? 0);
            var declared = declaredCount ?? samples;
            var tfhd = defaultDuration == null
                ? FullBox("tfhd", 0, 0x020000, U32(trackId))
                : FullBox("tfhd", 0, 0x020008, U32(trackId, defaultDuration.Value));
            var trun = durations != null
                ? FullBox("trun", 0, 0x000100, U32(declared), U32(durations.Select(d => (long)d).ToArray()))
                : FullBox("trun", 0, 0, U32(declared));
            return Box("moof", FullBox("mfhd", 0, 0, U32(1)), Box("traf", tfhd, trun));
        }
    }
}
