using System.Buffers.Binary;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Random access to the bytes of a file or buffer (Baileys <c>ByteSource</c>).</summary>
    public interface IByteSource
    {
        long Size { get; }

        /// <summary>Returns up to <paramref name="length"/> bytes at <paramref name="offset"/>; fewer only at the end of the source.</summary>
        Task<byte[]> ReadAsync(long offset, int length);
    }

    /// <summary>A box of an MP4/MOV file; <see cref="Start"/> and <see cref="End"/> exclude the box header.</summary>
    public readonly record struct Mp4Box(string Type, long Start, long End);

    /// <summary>How many more box headers one parse of a file may read, shared by every <c>ReadMp4Boxes</c> call of the parse.</summary>
    public sealed class Mp4BoxBudget
    {
        public int Boxes { get; set; }
    }

    /// <summary>The timescale and duration of an <c>mvhd</c> or <c>mdhd</c> box.</summary>
    public readonly record struct Mp4TimedHeader(uint Timescale, double Duration);

    /// <summary>
    /// Port of Baileys <c>Utils/audio-duration.ts</c> (#3095): reads the duration of an audio file from its container and frame headers,
    /// without decoding any audio. Everything here parses untrusted input, so every read is bounded, nothing is allocated from a size field
    /// in the file, every loop has a fixed upper bound and garbage yields null rather than an error.
    /// </summary>
    public static class AudioDurationUtil
    {
        /// <summary>The largest single read the parsers make, and the size of a window when walking frames.</summary>
        private const int ChunkSize = 64 * 1024;

        /// <summary>
        /// At most this many frames (ADTS, AMR) or MP4 fragment samples are walked. Past it, frames are estimated from the bytes walked so far;
        /// fragment samples make the duration unknown.
        /// </summary>
        private const int MaxFrames = 1 << 20;

        /// <summary>A parse stops listing boxes after this many in total, so a file of tiny boxes can't keep it busy.</summary>
        private const int MaxMp4Boxes = 65536;

        private static readonly byte[] Empty = [];

        // ---------------------------------------------------------------- sources

        public static IByteSource BufferSource(byte[] buffer) => new BufferByteSource(buffer);

        /// <summary>A source over a seekable stream (a file or a memory stream); the stream stays open and owned by the caller.</summary>
        public static IByteSource StreamSource(Stream stream) => new StreamByteSource(stream);

        private sealed class BufferByteSource(byte[] buffer) : IByteSource
        {
            public long Size => buffer.Length;

            public Task<byte[]> ReadAsync(long offset, int length)
            {
                if (offset < 0 || offset >= buffer.Length || length <= 0)
                {
                    return Task.FromResult(Empty);
                }

                var count = (int)Math.Min(Math.Min(length, ChunkSize * 2), buffer.Length - offset);
                return Task.FromResult(buffer.AsSpan((int)offset, count).ToArray());
            }
        }

        private sealed class StreamByteSource : IByteSource
        {
            private readonly Stream stream;

            public StreamByteSource(Stream stream)
            {
                this.stream = stream;
                Size = stream.Length;
            }

            public long Size { get; }

            public async Task<byte[]> ReadAsync(long offset, int length)
            {
                var count = (int)Math.Max(0, Math.Min(Math.Min(length, ChunkSize * 2), Size - offset));
                if (offset < 0 || count == 0)
                {
                    return Empty;
                }

                var data = new byte[count];
                stream.Position = offset;
                var total = 0;
                while (total < count)
                {
                    var read = await stream.ReadAsync(data.AsMemory(total, count - total)).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                return total == count ? data : data.AsSpan(0, total).ToArray();
            }
        }

        /// <summary>Serves small reads out of a sliding window, so walking thousands of frame headers costs a few file reads.</summary>
        private sealed class WindowedReader(IByteSource source)
        {
            private byte[] window = Empty;
            private long windowStart;

            /// <summary>The <paramref name="length"/> bytes at <paramref name="offset"/> (length &lt;= <see cref="ChunkSize"/>), or null past the end of the source.</summary>
            public async Task<byte[]?> Get(long offset, int length)
            {
                if (offset < windowStart || offset + length > windowStart + window.Length)
                {
                    window = await source.ReadAsync(offset, ChunkSize).ConfigureAwait(false);
                    windowStart = offset;
                }

                var start = offset - windowStart;
                return start + length <= window.Length ? window.AsSpan((int)start, length).ToArray() : null;
            }
        }

        // ---------------------------------------------------------------- byte helpers

        private static bool StartsWith(byte[] data, string text, long offset = 0)
        {
            if (offset < 0 || data.Length < offset + text.Length)
            {
                return false;
            }

            for (var i = 0; i < text.Length; i++)
            {
                if (data[offset + i] != (byte)text[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static string Latin1(byte[] data, int start, int end)
        {
            end = Math.Min(end, data.Length);
            return start >= end ? "" : System.Text.Encoding.Latin1.GetString(data, start, end - start);
        }

        private static uint U32BE(byte[] data, long offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)offset, 4));
        private static int I32BE(byte[] data, long offset) => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan((int)offset, 4));
        private static ulong U64BE(byte[] data, long offset) => BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan((int)offset, 8));
        private static uint U32LE(byte[] data, long offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)offset, 4));
        private static int I32LE(byte[] data, long offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan((int)offset, 4));

        // ---------------------------------------------------------------- MP4

        public static Mp4BoxBudget NewMp4BoxBudget() => new() { Boxes = MaxMp4Boxes };

        /// <summary>Lists the boxes between <paramref name="start"/> and <paramref name="end"/> of an MP4/MOV file; start and end of each box exclude its header.</summary>
        public static async Task<List<Mp4Box>> ReadMp4Boxes(IByteSource source, long start, long end, Mp4BoxBudget budget)
        {
            var boxes = new List<Mp4Box>();
            var offset = start;
            while (offset + 8 <= end && budget.Boxes > 0)
            {
                budget.Boxes--;
                var header = await source.ReadAsync(offset, 16).ConfigureAwait(false);
                if (header.Length < 8)
                {
                    break;
                }

                long size = U32BE(header, 0);
                long headerSize = 8;
                if (size == 1)
                {
                    if (header.Length < 16)
                    {
                        break;
                    }

                    var wide = U64BE(header, 8);
                    if (wide > long.MaxValue)
                    {
                        break;
                    }

                    size = (long)wide;
                    headerSize = 16;
                }
                else if (size == 0)
                {
                    // a size of 0 means the box runs to the end of its parent
                    size = end - offset;
                }

                if (size < headerSize || size > end - offset)
                {
                    break;
                }

                boxes.Add(new Mp4Box(Latin1(header, 4, 8), offset + headerSize, offset + size));
                offset += size;
            }

            return boxes;
        }

        public static Task<byte[]> ReadMp4BoxData(IByteSource source, Mp4Box box, int length)
            => source.ReadAsync(box.Start, (int)Math.Min(length, box.End - box.Start));

        private static async Task<List<Mp4Box>> ReadMp4Children(IByteSource source, Mp4Box? box, Mp4BoxBudget budget)
            => box is { } b ? await ReadMp4Boxes(source, b.Start, b.End, budget).ConfigureAwait(false) : [];

        private static Mp4Box? Find(List<Mp4Box> boxes, string type)
        {
            foreach (var box in boxes)
            {
                if (box.Type == type) return box;
            }

            return null;
        }

        /// <summary>The timescale and duration of an <c>mvhd</c> or <c>mdhd</c> box, which share the layout of these two fields.</summary>
        public static async Task<Mp4TimedHeader?> ReadMp4TimedHeader(IByteSource source, Mp4Box? box)
        {
            if (box is not { } b)
            {
                return null;
            }

            var data = await ReadMp4BoxData(source, b, 32).ConfigureAwait(false);
            if (data.Length == 0)
            {
                return null;
            }

            var isV1 = data[0] == 1;
            // only versions 0 and 1 are defined, so the fields of any other version can't be located
            if ((data[0] != 0 && !isV1) || data.Length < (isV1 ? 32 : 20))
            {
                return null;
            }

            var timescale = U32BE(data, isV1 ? 20 : 12);
            var duration = isV1 ? U64BE(data, 24) : U32BE(data, 16);
            // fragmented MP4s leave the duration at 0, and all 1s means "unknown"
            var unknownDuration = isV1 ? ulong.MaxValue : uint.MaxValue;
            if (timescale == 0 || duration == 0 || duration == unknownDuration)
            {
                return null;
            }

            return new Mp4TimedHeader(timescale, duration);
        }

        /// <summary>A longer edit list is ignored, the track's own duration is used instead.</summary>
        private const int MaxEditListEntries = 64;

        /// <summary>The presented length of a track, in the movie's timescale, from its edit list.</summary>
        private static async Task<double?> ReadMp4EditListDuration(IByteSource source, Mp4Box elst)
        {
            var header = await ReadMp4BoxData(source, elst, 8).ConfigureAwait(false);
            if (header.Length < 8 || header[0] > 1)
            {
                return null;
            }

            var isV1 = header[0] == 1;
            var entrySize = isV1 ? 20 : 12;
            var count = U32BE(header, 4);
            if (count == 0 || count > MaxEditListEntries)
            {
                return null;
            }

            var data = await ReadMp4BoxData(source, elst, 8 + (int)count * entrySize).ConfigureAwait(false);
            if (data.Length < 8 + (int)count * entrySize)
            {
                return null;
            }

            // every edit plays for its segment duration, including empty edits (a gap before the track starts)
            double total = 0;
            for (var i = 0; i < count; i++)
            {
                var entry = 8 + i * entrySize;
                total += isV1 ? U64BE(data, entry) : U32BE(data, entry);
            }

            return total == 0 ? null : total;
        }

        private sealed record Mp4FullBox(int Version, int Flags, byte[] Data);

        /// <summary>The version and flags of a full box, then the data after them.</summary>
        private static async Task<Mp4FullBox?> ReadMp4FullBox(IByteSource source, Mp4Box? box, int length)
        {
            var data = box is { } b ? await ReadMp4BoxData(source, b, length).ConfigureAwait(false) : Empty;
            return data.Length >= 4 ? new Mp4FullBox(data[0], (int)(U32BE(data, 0) & 0xffffff), data) : null;
        }

        /// <summary>The u32 at <paramref name="offset"/> of a version 0 box or <paramref name="offsetV1"/> of a version 1 box, where <paramref name="isWideInV1"/> makes it a u64.</summary>
        private static double? ReadMp4Field(Mp4FullBox box, int offset, int offsetV1, bool isWideInV1 = false)
        {
            var at = box.Version != 0 ? offsetV1 : offset;
            var isWide = box.Version == 1 && isWideInV1;
            if (box.Version > 1 || box.Data.Length < at + (isWide ? 8 : 4))
            {
                return null;
            }

            return isWide ? U64BE(box.Data, at) : U32BE(box.Data, at);
        }

        private sealed class WalkedSamples
        {
            public long Samples { get; set; }
        }

        /// <summary>
        /// The summed sample durations of one trun box, or null if they can't be read. Per-sample durations are walked through a window rather
        /// than loaded, and only up to <see cref="MaxFrames"/> of them over the whole file.
        /// </summary>
        private static async Task<double?> ReadMp4TrunDuration(IByteSource source, WindowedReader reader, Mp4Box trunBox, double? defaultDuration, WalkedSamples walked)
        {
            var trun = await ReadMp4FullBox(source, trunBox, 8).ConfigureAwait(false);
            if (trun == null || trun.Data.Length < 8)
            {
                return null;
            }

            var count = U32BE(trun.Data, 4);
            if ((trun.Flags & 0x100) == 0)
            {
                return defaultDuration == null ? null : count * defaultDuration;
            }

            // each sample record holds whichever of duration, size, flags and composition offset the flags select
            var recordSize = 4 * new[] { 0x100, 0x200, 0x400, 0x800 }.Count(flag => (trun.Flags & flag) != 0);
            var first = trunBox.Start + 8 + ((trun.Flags & 0x01) != 0 ? 4 : 0) + ((trun.Flags & 0x04) != 0 ? 4 : 0);
            walked.Samples += count;
            if (first + count * (long)recordSize > trunBox.End || walked.Samples > MaxFrames)
            {
                return null;
            }

            double total = 0;
            for (long i = 0; i < count; i++)
            {
                var record = await reader.Get(first + i * recordSize, 4).ConfigureAwait(false);
                if (record == null)
                {
                    return null;
                }

                total += U32BE(record, 0);
            }

            return total;
        }

        /// <summary>Adds up the sample durations of one track over all of a fragmented file's movie fragments.</summary>
        private static async Task<double?> ReadMp4FragmentsDuration(IByteSource source, List<Mp4Box> topLevel, Mp4BoxBudget budget, uint trackId, double? trexDefaultDuration)
        {
            var reader = new WindowedReader(source);
            var walked = new WalkedSamples();
            double total = 0;
            foreach (var moof in topLevel.Where(box => box.Type == "moof"))
            {
                foreach (var traf in (await ReadMp4Children(source, moof, budget).ConfigureAwait(false)).Where(box => box.Type == "traf"))
                {
                    var trafChildren = await ReadMp4Children(source, traf, budget).ConfigureAwait(false);
                    var tfhd = await ReadMp4FullBox(source, Find(trafChildren, "tfhd"), 28).ConfigureAwait(false);
                    if (tfhd == null || tfhd.Data.Length < 8 || U32BE(tfhd.Data, 4) != trackId)
                    {
                        continue;
                    }

                    // optional fields: base data offset (0x01), sample description index (0x02), default sample duration (0x08)
                    var durationOffset = 8 + ((tfhd.Flags & 0x01) != 0 ? 8 : 0) + ((tfhd.Flags & 0x02) != 0 ? 4 : 0);
                    double? defaultDuration = (tfhd.Flags & 0x08) != 0 && tfhd.Data.Length >= durationOffset + 4
                        ? U32BE(tfhd.Data, durationOffset)
                        : trexDefaultDuration;

                    foreach (var trunBox in trafChildren.Where(box => box.Type == "trun"))
                    {
                        var duration = await ReadMp4TrunDuration(source, reader, trunBox, defaultDuration, walked).ConfigureAwait(false);
                        if (duration == null)
                        {
                            return null;
                        }

                        total += duration.Value;
                    }
                }
            }

            return total == 0 ? null : total;
        }

        /// <summary>
        /// The duration of an MP4/M4A audio file: the sound track's edit list (which trims the encoder's priming samples), else its media header,
        /// else the movie header. A fragmented file (as recorded by browsers) has none of these, so its mvex/mehd is used, else the sound track's
        /// fragments are added up.
        /// </summary>
        private static async Task<double?> ReadMp4Duration(IByteSource source)
        {
            var budget = NewMp4BoxBudget();
            var topLevel = await ReadMp4Boxes(source, 0, source.Size, budget).ConfigureAwait(false);
            var moovChildren = await ReadMp4Children(source, Find(topLevel, "moov"), budget).ConfigureAwait(false);
            var mvhdBox = Find(moovChildren, "mvhd");
            var mvhd = await ReadMp4TimedHeader(source, mvhdBox).ConfigureAwait(false);

            (uint Id, double Timescale)? soundTrack = null;
            foreach (var trak in moovChildren.Where(box => box.Type == "trak"))
            {
                var trakChildren = await ReadMp4Children(source, trak, budget).ConfigureAwait(false);
                var mdiaChildren = await ReadMp4Children(source, Find(trakChildren, "mdia"), budget).ConfigureAwait(false);
                var hdlr = Find(mdiaChildren, "hdlr");
                if (hdlr is not { } hdlrBox || Latin1(await ReadMp4BoxData(source, hdlrBox, 12).ConfigureAwait(false), 8, 12) != "soun")
                {
                    continue;
                }

                var elst = Find(await ReadMp4Children(source, Find(trakChildren, "edts"), budget).ConfigureAwait(false), "elst");
                var edited = mvhd != null && elst is { } elstBox ? await ReadMp4EditListDuration(source, elstBox).ConfigureAwait(false) : null;
                if (mvhd != null && edited != null)
                {
                    return edited.Value / mvhd.Value.Timescale;
                }

                var mdhdBox = Find(mdiaChildren, "mdhd");
                var mdhd = await ReadMp4TimedHeader(source, mdhdBox).ConfigureAwait(false);
                if (mdhd != null)
                {
                    return mdhd.Value.Duration / mdhd.Value.Timescale;
                }

                var tkhd = await ReadMp4FullBox(source, Find(trakChildren, "tkhd"), 24).ConfigureAwait(false);
                var mdhdHeader = await ReadMp4FullBox(source, mdhdBox, 24).ConfigureAwait(false);
                // track ID and timescale sit after the creation and modification times, which are 64-bit in version 1
                var id = tkhd != null ? ReadMp4Field(tkhd, 12, 20) : null;
                var timescale = mdhdHeader != null ? ReadMp4Field(mdhdHeader, 12, 20) : null;
                soundTrack = id is > 0 && timescale is > 0 ? ((uint)id.Value, timescale.Value) : null;
                break;
            }

            if (mvhd != null)
            {
                return mvhd.Value.Duration / mvhd.Value.Timescale;
            }

            var mvexChildren = await ReadMp4Children(source, Find(moovChildren, "mvex"), budget).ConfigureAwait(false);
            // mehd holds the length of the whole fragmented movie, in the movie's timescale
            var mehd = await ReadMp4FullBox(source, Find(mvexChildren, "mehd"), 12).ConfigureAwait(false);
            var mvhdHeader = await ReadMp4FullBox(source, mvhdBox, 24).ConfigureAwait(false);
            var movieTimescale = mvhdHeader != null ? ReadMp4Field(mvhdHeader, 12, 20) : null;
            var fragmentDuration = mehd != null ? ReadMp4Field(mehd, 4, 4, true) : null;
            if (movieTimescale is > 0 && fragmentDuration is > 0)
            {
                return fragmentDuration.Value / movieTimescale.Value;
            }

            if (soundTrack is not { } track)
            {
                return null;
            }

            double? trexDefaultDuration = null;
            foreach (var trexBox in mvexChildren.Where(box => box.Type == "trex"))
            {
                var trex = await ReadMp4BoxData(source, trexBox, 20).ConfigureAwait(false);
                if (trex.Length >= 20 && U32BE(trex, 4) == track.Id)
                {
                    trexDefaultDuration = U32BE(trex, 12);
                }
            }

            var total = await ReadMp4FragmentsDuration(source, topLevel, budget, track.Id, trexDefaultDuration).ConfigureAwait(false);
            return total is > 0 ? total / track.Timescale : null;
        }

        // ---------------------------------------------------------------- Ogg (Opus, Vorbis, FLAC)

        private const int OggHeaderSize = 27;

        /// <summary>Header + 255 lacing values + 255 segments of 255 bytes.</summary>
        private const int OggMaxPageSize = OggHeaderSize + 255 + 255 * 255;
        private const int MaxOggTailCandidates = 64;

        private static uint[]? oggCrcTable;

        private static uint OggCrc(ReadOnlySpan<byte> page)
        {
            var table = oggCrcTable;
            if (table == null)
            {
                table = new uint[256];
                for (uint i = 0; i < 256; i++)
                {
                    var value = i << 24;
                    for (var bit = 0; bit < 8; bit++)
                    {
                        value = (value & 0x80000000) != 0 ? (value << 1) ^ 0x04c11db7 : value << 1;
                    }

                    table[i] = value;
                }

                oggCrcTable = table;
            }

            uint crc = 0;
            for (var i = 0; i < page.Length; i++)
            {
                // the checksum field itself counts as zeroes
                var b = i >= 22 && i < 26 ? (byte)0 : page[i];
                crc = (crc << 8) ^ table[((crc >> 24) ^ b) & 0xff];
            }

            return crc;
        }

        private readonly record struct OggPage(uint Serial, long? Granule, int PayloadStart, int End);

        /// <summary>Parses the page starting at <paramref name="offset"/> of <paramref name="data"/>, if all of it is within <paramref name="data"/>.</summary>
        private static OggPage? ParseOggPage(byte[] data, int offset, bool checkCrc)
        {
            if (offset + OggHeaderSize > data.Length || !StartsWith(data, "OggS", offset) || data[offset + 4] != 0)
            {
                return null;
            }

            int segmentCount = data[offset + 26];
            var payloadStart = offset + OggHeaderSize + segmentCount;
            if (payloadStart > data.Length)
            {
                return null;
            }

            var end = payloadStart;
            for (var i = 0; i < segmentCount; i++)
            {
                end += data[offset + OggHeaderSize + i];
            }

            if (end > data.Length || (checkCrc && OggCrc(data.AsSpan(offset, end - offset)) != U32LE(data, offset + 22)))
            {
                return null;
            }

            var low = U32LE(data, offset + 6);
            var high = I32LE(data, offset + 10);
            // -1 means no packet ends on this page; anything past 2^53 can't be a real sample count
            long? granule = high < 0 || high > 0x1fffff ? null : high * 0x100000000L + low;
            return new OggPage(U32LE(data, offset + 14), granule, payloadStart, end);
        }

        /// <summary>The identification header on the first page: how the granule position maps to seconds.</summary>
        private static (double SampleRate, int PreSkip)? ReadOggStreamInfo(byte[] data, OggPage page)
        {
            var packet = data.AsSpan(page.PayloadStart, page.End - page.PayloadStart).ToArray();
            if (StartsWith(packet, "OpusHead") && packet.Length >= 19)
            {
                // Opus granules always count 48 kHz samples, and include the pre-skip the decoder drops
                return (48000, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(10, 2)));
            }

            if (StartsWith(packet, "\u0001vorbis") && packet.Length >= 16)
            {
                return (U32LE(packet, 12), 0);
            }

            // Ogg FLAC: 0x7F "FLAC", version, header count, "fLaC", then the STREAMINFO block
            if (StartsWith(packet, "\u007fFLAC") && StartsWith(packet, "fLaC", 9) && packet.Length >= 30)
            {
                return ((packet[27] << 12) | (packet[28] << 4) | (packet[29] >> 4), 0);
            }

            return null;
        }

        /// <summary>The last start of "OggS" in the first <paramref name="limit"/> bytes of <paramref name="data"/>, or -1.</summary>
        private static int LastIndexOfOggS(byte[] data, int limit) => data.AsSpan(0, Math.Min(data.Length, limit)).LastIndexOf("OggS"u8);

        /// <summary>The granule position of the last page of the stream over its sample rate.</summary>
        private static async Task<double?> ReadOggDuration(IByteSource source)
        {
            var head = await source.ReadAsync(0, OggMaxPageSize).ConfigureAwait(false);
            var first = ParseOggPage(head, 0, true);
            var info = first != null ? ReadOggStreamInfo(head, first.Value) : null;
            if (first == null || info == null || info.Value.SampleRate == 0)
            {
                return null;
            }

            // the last complete page starts within the last two maximum page sizes, even if the file is cut short
            var tailStart = Math.Max(0, source.Size - 2L * OggMaxPageSize);
            var tail = await source.ReadAsync(tailStart, (int)(source.Size - tailStart)).ConfigureAwait(false);
            // "OggS" can also turn up inside audio data; checking each candidate's CRC costs up to a page,
            // so a tail stuffed with fake page headers is given up on after a few
            var offset = LastIndexOfOggS(tail, tail.Length);
            for (var i = 0; i < MaxOggTailCandidates && offset >= 0; i++)
            {
                var page = ParseOggPage(tail, offset, true);
                if (page != null && page.Value.Serial == first.Value.Serial && page.Value.Granule != null)
                {
                    var samples = page.Value.Granule.Value - info.Value.PreSkip;
                    return samples > 0 ? samples / info.Value.SampleRate : null;
                }

                offset = offset > 0 ? LastIndexOfOggS(tail, offset - 1 + 4) : -1;
            }

            return null;
        }

        // ---------------------------------------------------------------- FLAC

        /// <summary>Total samples over the sample rate, both from the STREAMINFO block every FLAC file starts with.</summary>
        private static async Task<double?> ReadFlacDuration(IByteSource source, long start)
        {
            var data = await source.ReadAsync(start, 26).ConfigureAwait(false);
            // STREAMINFO is always the first metadata block (type 0) and is 34 bytes long
            if (data.Length < 26 || !StartsWith(data, "fLaC") || (data[4] & 0x7f) != 0)
            {
                return null;
            }

            var sampleRate = (data[18] << 12) | (data[19] << 4) | (data[20] >> 4);
            var samples = (data[21] & 0x0f) * 0x100000000L + U32BE(data, 22);
            return sampleRate != 0 && samples != 0 ? (double)samples / sampleRate : null;
        }

        // ---------------------------------------------------------------- WAV

        /// <summary>Chunks before the data chunk beyond this many are not looked at.</summary>
        private const int MaxRiffChunks = 256;

        /// <summary>The size of the data chunk over the byte rate from the fmt chunk.</summary>
        private static async Task<double?> ReadWavDuration(IByteSource source)
        {
            uint byteRate = 0;
            long offset = 12;
            for (var i = 0; i < MaxRiffChunks && offset + 8 <= source.Size; i++)
            {
                var header = await source.ReadAsync(offset, 20).ConfigureAwait(false);
                if (header.Length < 8)
                {
                    break;
                }

                var id = Latin1(header, 0, 4);
                long size = U32LE(header, 4);
                if (id == "fmt ")
                {
                    // format tag, channels, sample rate, then the average bytes per second
                    if (size < 16 || header.Length < 20)
                    {
                        return null;
                    }

                    byteRate = U32LE(header, 16);
                }
                else if (id == "data")
                {
                    // streamed WAVs leave the size at 0 or all 1s, and a cut-short file has less than it says
                    var available = source.Size - offset - 8;
                    var dataSize = size == 0 || size == 0xffffffff || size > available ? available : size;
                    return byteRate != 0 ? (double)dataSize / byteRate : null;
                }

                // chunks are padded to an even length
                offset += 8 + size + (size % 2);
            }

            return null;
        }

        // ---------------------------------------------------------------- frame counting (ADTS, AMR)

        /// <summary>
        /// Walks the frames from <paramref name="start"/>, asking <paramref name="frameAt"/> for the length and sample count of each. Stops at the end
        /// of the file or the first byte that isn't a frame.
        /// </summary>
        private static async Task<double> CountFrames(IByteSource source, long start, int headerSize, Func<byte[], (int Length, int Samples)?> frameAt)
        {
            var reader = new WindowedReader(source);
            var offset = start;
            double samples = 0;
            var frames = 0;
            for (; frames < MaxFrames; frames++)
            {
                var header = await reader.Get(offset, headerSize).ConfigureAwait(false);
                var frame = header != null ? frameAt(header) : null;
                if (frame == null || offset + frame.Value.Length > source.Size)
                {
                    break;
                }

                samples += frame.Value.Samples;
                offset += frame.Value.Length;
            }

            if (frames == MaxFrames && offset < source.Size)
            {
                samples *= (double)(source.Size - start) / (offset - start);
            }

            return samples;
        }

        private static readonly int[] AdtsSampleRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

        private static bool IsAdtsHeader(byte[] data, int offset = 0)
            => data.Length >= offset + 7 && data[offset] == 0xff && (data[offset + 1] & 0xf6) == 0xf0;

        /// <summary>Each ADTS frame holds 1-4 raw blocks of 1024 samples, at the sample rate of the first frame.</summary>
        private static async Task<double?> ReadAdtsDuration(IByteSource source, long start)
        {
            var first = await source.ReadAsync(start, 7).ConfigureAwait(false);
            if (!IsAdtsHeader(first))
            {
                return null;
            }

            var sampleRateIndex = (first[2] >> 2) & 0x0f;
            if (sampleRateIndex >= AdtsSampleRates.Length)
            {
                return null;
            }

            var sampleRate = AdtsSampleRates[sampleRateIndex];
            var samples = await CountFrames(source, start, 7, header =>
            {
                var length = ((header[3] & 0x03) << 11) | (header[4] << 3) | (header[5] >> 5);
                if (!IsAdtsHeader(header) || ((header[2] >> 2) & 0x0f) != sampleRateIndex || length < 7)
                {
                    return null;
                }

                return (length, ((header[6] & 0x03) + 1) * 1024);
            }).ConfigureAwait(false);
            return samples / sampleRate;
        }

        // sizes in bytes, header included, of each frame type; 15 is "no data", a 1-byte frame of silence
        private static readonly int[] AmrNbFrameSizes = [13, 14, 16, 18, 20, 21, 27, 32, 6, 1, 1, 1, 1, 1, 1, 1];
        private static readonly int[] AmrWbFrameSizes = [18, 24, 33, 37, 41, 47, 51, 59, 61, 6, 1, 1, 1, 1, 1, 1];

        /// <summary>Every AMR frame is 20 ms; the frame type in each 1-byte header gives its size.</summary>
        private static async Task<double?> ReadAmrDuration(IByteSource source, long start, int[] frameSizes)
        {
            var samples = await CountFrames(source, start, 1, header =>
            {
                // the first bit is always 0 in the storage format
                if ((header[0] & 0x80) != 0)
                {
                    return null;
                }

                return (frameSizes[(header[0] >> 3) & 0x0f], 1);
            }).ConfigureAwait(false);
            return samples * 0.02;
        }

        // ---------------------------------------------------------------- MP3

        private static readonly int[] Mp3V1L1 = [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448];
        private static readonly int[] Mp3V1L2 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384];
        private static readonly int[] Mp3V1L3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        private static readonly int[] Mp3V2L1 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256];
        private static readonly int[] Mp3V2L23 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

        private static int[]? Mp3SampleRates(int version) => version switch
        {
            3 => [44100, 48000, 32000],
            2 => [22050, 24000, 16000],
            0 => [11025, 12000, 8000],
            _ => null,
        };

        private readonly record struct Mp3Frame(int Bitrate, int SampleRate, int Samples, int Length, int SideInfo);

        private static Mp3Frame? ParseMp3Header(byte[] data, int offset)
        {
            if (offset < 0 || offset + 4 > data.Length || data[offset] != 0xff || (data[offset + 1] & 0xe0) != 0xe0)
            {
                return null;
            }

            var version = (data[offset + 1] >> 3) & 0x03; // 3 = MPEG 1, 2 = MPEG 2, 0 = MPEG 2.5
            var layer = (data[offset + 1] >> 1) & 0x03; // 3 = I, 2 = II, 1 = III
            var bitrateIndex = data[offset + 2] >> 4;
            var rates = Mp3SampleRates(version);
            var sampleRateIndex = (data[offset + 2] >> 2) & 0x03;
            var sampleRate = rates != null && sampleRateIndex < rates.Length ? rates[sampleRateIndex] : 0;
            var padding = (data[offset + 2] >> 1) & 0x01;
            var mono = data[offset + 3] >> 6 == 3;
            if (version == 1 || layer == 0 || sampleRate == 0)
            {
                return null;
            }

            var isV1 = version == 3;
            var table = layer == 3
                ? (isV1 ? Mp3V1L1 : Mp3V2L1)
                : isV1
                    ? (layer == 2 ? Mp3V1L2 : Mp3V1L3)
                    : Mp3V2L23;
            // index 0 is the "free" bitrate, which can't be located without decoding; 15 is invalid
            var bitrate = (bitrateIndex < table.Length ? table[bitrateIndex] : 0) * 1000;
            if (bitrate == 0)
            {
                return null;
            }

            var samples = layer == 3 ? 384 : layer == 1 && !isV1 ? 576 : 1152;
            var length = layer == 3
                ? ((int)Math.Floor(12.0 * bitrate / sampleRate) + padding) * 4
                : (int)Math.Floor((samples / 8.0) * bitrate / sampleRate) + padding;
            var sideInfo = isV1 ? (mono ? 17 : 32) : mono ? 9 : 17;
            return new Mp3Frame(bitrate, sampleRate, samples, length, sideInfo);
        }

        /// <summary>
        /// The frame count from a Xing/Info or VBRI header in the first frame, else the size of the audio over the bitrate of the first frame,
        /// which is exact for constant bitrate files.
        /// </summary>
        private static async Task<double?> ReadMp3Duration(IByteSource source, long start, bool searchForSync)
        {
            var data = await source.ReadAsync(start, ChunkSize).ConfigureAwait(false);
            // junk or a mis-sized tag can sit between an ID3 tag and the first frame, so after a tag the first
            // frame is searched for; a frame header only counts if another one follows it (or the file ends)
            var offset = 0;
            Mp3Frame? frame = null;
            for (; offset <= (searchForSync ? data.Length - 4 : 0); offset++)
            {
                frame = ParseMp3Header(data, offset);
                var next = offset + (frame?.Length ?? 0);
                if (frame != null && (ParseMp3Header(data, next) != null || (next >= data.Length && start + data.Length >= source.Size)))
                {
                    break;
                }

                frame = null;
            }

            if (frame is not { } first)
            {
                return null;
            }

            var xing = offset + 4 + first.SideInfo;
            if (StartsWith(data, "Xing", xing) || StartsWith(data, "Info", xing))
            {
                var flags = data.Length >= xing + 12 ? U32BE(data, xing + 4) : 0;
                if ((flags & 0x01) != 0)
                {
                    return (double)U32BE(data, xing + 8) * first.Samples / first.SampleRate;
                }
            }

            // VBRI always sits 32 bytes after the frame header
            var vbri = offset + 4 + 32;
            if (StartsWith(data, "VBRI", vbri) && data.Length >= vbri + 18)
            {
                return (double)U32BE(data, vbri + 14) * first.Samples / first.SampleRate;
            }

            // leave out an ID3v1 tag at the end
            var end = source.Size >= 128 && StartsWith(await source.ReadAsync(source.Size - 128, 3).ConfigureAwait(false), "TAG") ? source.Size - 128 : source.Size;
            var audioBytes = end - start - offset;
            return audioBytes > 0 ? audioBytes * 8.0 / first.Bitrate : null;
        }

        // ---------------------------------------------------------------- dispatch

        /// <summary>ID3v2 tags stacked at the start beyond this many are not skipped.</summary>
        private const int MaxId3Tags = 4;

        /// <summary>The offset past any ID3v2 tags at the start of the file.</summary>
        private static async Task<long> SkipId3Tags(IByteSource source)
        {
            long offset = 0;
            for (var i = 0; i < MaxId3Tags; i++)
            {
                var header = await source.ReadAsync(offset, 10).ConfigureAwait(false);
                if (header.Length < 10 || !StartsWith(header, "ID3"))
                {
                    break;
                }

                // the size is "synchsafe": 7 bits per byte
                var size = (header[6] << 21) | (header[7] << 14) | (header[8] << 7) | header[9];
                var hasFooter = (header[5] & 0x10) != 0;
                offset += 10 + size + (hasFooter ? 10 : 0);
            }

            return offset;
        }

        private static readonly HashSet<string> Mp4TopLevelBoxes = new(StringComparer.Ordinal) { "ftyp", "moov", "mdat", "free", "skip", "wide", "pnot" };

        /// <summary>The duration in seconds of the audio in <paramref name="source"/>, or null if the format isn't recognised or the duration can't be read.</summary>
        public static async Task<double?> ReadAudioDuration(IByteSource source)
        {
            var head = await source.ReadAsync(0, 16).ConfigureAwait(false);
            double? duration = null;
            if (StartsWith(head, "OggS"))
            {
                duration = await ReadOggDuration(source).ConfigureAwait(false);
            }
            else if (StartsWith(head, "RIFF") && StartsWith(head, "WAVE", 8))
            {
                duration = await ReadWavDuration(source).ConfigureAwait(false);
            }
            else if (StartsWith(head, "#!AMR-WB\n"))
            {
                duration = await ReadAmrDuration(source, 9, AmrWbFrameSizes).ConfigureAwait(false);
            }
            else if (StartsWith(head, "#!AMR\n"))
            {
                duration = await ReadAmrDuration(source, 6, AmrNbFrameSizes).ConfigureAwait(false);
            }
            else if (Mp4TopLevelBoxes.Contains(Latin1(head, 4, 8)))
            {
                duration = await ReadMp4Duration(source).ConfigureAwait(false);
            }
            else
            {
                var start = await SkipId3Tags(source).ConfigureAwait(false);
                var frame = await source.ReadAsync(start, 4).ConfigureAwait(false);
                if (StartsWith(frame, "fLaC"))
                {
                    duration = await ReadFlacDuration(source, start).ConfigureAwait(false);
                }
                else if (IsAdtsHeader(await source.ReadAsync(start, 7).ConfigureAwait(false)))
                {
                    duration = await ReadAdtsDuration(source, start).ConfigureAwait(false);
                }
                else if (start > 0 || ParseMp3Header(frame, 0) != null)
                {
                    duration = await ReadMp3Duration(source, start, start > 0).ConfigureAwait(false);
                }
            }

            return duration is { } d && double.IsFinite(d) && d > 0 && d <= 0xffffffff ? d : null;
        }
    }
}
