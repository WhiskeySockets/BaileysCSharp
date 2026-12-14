namespace BaileysCSharp.Core.Utils
{
    /// <summary>The duration and display size read from an MP4/MOV video (Baileys <c>getVideoMetadata</c>).</summary>
    public readonly record struct VideoMetadata(uint? Seconds, uint? Width, uint? Height);

    public static partial class MediaMessageUtil
    {
        /// <summary>A stream longer than this is not read to the end, and its duration is reported as unknown.</summary>
        private const long MaxAudioStreamBytes = 64 * 1024 * 1024;

        /// <summary>Parse errors from malformed input mean "unknown duration"; I/O errors still reach the caller.</summary>
        internal static async Task<double?> GetAudioDuration(IByteSource source)
        {
            try
            {
                return await AudioDurationUtil.ReadAudioDuration(source).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException)
            {
                return null;
            }
        }

        /// <summary>
        /// Baileys <c>getAudioDuration</c> (#3095): the duration in seconds of an Ogg (Opus, Vorbis, FLAC), MP4/M4A, MP3, AAC (ADTS), WAV, AMR or
        /// FLAC file, read from its headers without decoding it. Null for other formats and files whose duration can't be read.
        /// </summary>
        public static Task<double?> GetAudioDuration(byte[] buffer) => GetAudioDuration(AudioDurationUtil.BufferSource(buffer));

        /// <summary>A file path is read in place, only the parts that are needed.</summary>
        public static async Task<double?> GetAudioDuration(string filePath)
        {
            await using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
            return await GetAudioDuration(AudioDurationUtil.StreamSource(file)).ConfigureAwait(false);
        }

        /// <summary>A stream is buffered, and if it runs past 64 MiB it is not read further and the result is null. The stream is not closed.</summary>
        public static async Task<double?> GetAudioDuration(Stream stream)
        {
            if (stream is MemoryStream memory && memory.TryGetBuffer(out var segment) && segment.Array != null)
            {
                return await GetAudioDuration(segment.AsSpan().ToArray()).ConfigureAwait(false);
            }

            using var buffered = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
            {
                if (buffered.Length + read > MaxAudioStreamBytes)
                {
                    return null;
                }

                buffered.Write(chunk, 0, read);
            }

            return await GetAudioDuration(buffered.ToArray()).ConfigureAwait(false);
        }

        /// <summary>WebP header bytes needed to tell whether the file is animated.</summary>
        private const int WebpAnimationHeaderLength = 21;

        /// <summary>
        /// Same check as WA Web's <c>WAWebWebp.isAnimatedWebp</c> (#3085): a RIFF/WEBP file whose first chunk is VP8X, with the animation bit
        /// (0x02) set in the VP8X flags byte.
        /// </summary>
        public static bool IsAnimatedWebp(ReadOnlySpan<byte> buffer)
            => buffer.Length >= WebpAnimationHeaderLength
               && buffer[..4].SequenceEqual("RIFF"u8)
               && buffer.Slice(8, 4).SequenceEqual("WEBP"u8)
               && buffer.Slice(12, 4).SequenceEqual("VP8X"u8)
               && (buffer[20] & 0x02) != 0;

        /// <summary>Reads the WebP header of a file on disk and checks it with <see cref="IsAnimatedWebp"/>.</summary>
        public static async Task<bool> IsAnimatedWebpFile(string filePath)
        {
            await using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            var header = new byte[WebpAnimationHeaderLength];
            var total = 0;
            while (total < header.Length)
            {
                var read = await file.ReadAsync(header.AsMemory(total)).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }

            return IsAnimatedWebp(header.AsSpan(0, total));
        }

        /// <summary>
        /// Baileys <c>getVideoMetadata</c> (#3083): the duration and display size of an MP4/MOV video from its <c>moov</c> box, without loading the
        /// file into memory or needing ffmpeg. Null if the file is not an MP4/MOV or carries neither value.
        /// </summary>
        public static async Task<VideoMetadata?> GetVideoMetadata(string filePath)
        {
            await using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
            return await GetVideoMetadata(AudioDurationUtil.StreamSource(file)).ConfigureAwait(false);
        }

        public static async Task<VideoMetadata?> GetVideoMetadata(byte[] buffer)
            => await GetVideoMetadata(AudioDurationUtil.BufferSource(buffer)).ConfigureAwait(false);

        internal static async Task<VideoMetadata?> GetVideoMetadata(IByteSource source)
        {
            try
            {
                var budget = AudioDurationUtil.NewMp4BoxBudget();
                var moov = (await AudioDurationUtil.ReadMp4Boxes(source, 0, source.Size, budget).ConfigureAwait(false)).Where(b => b.Type == "moov").Select(b => (Mp4Box?)b).FirstOrDefault();
                if (moov is not { } moovBox)
                {
                    return null;
                }

                var moovChildren = await AudioDurationUtil.ReadMp4Boxes(source, moovBox.Start, moovBox.End, budget).ConfigureAwait(false);
                uint? seconds = null, width = null, height = null;

                var mvhd = await AudioDurationUtil.ReadMp4TimedHeader(source, moovChildren.Where(b => b.Type == "mvhd").Select(b => (Mp4Box?)b).FirstOrDefault()).ConfigureAwait(false);
                if (mvhd is { } header)
                {
                    // WA Web rounds the duration up (WAWebMediaGatherAndSetMetadataNoOpaque)
                    var rounded = Math.Ceiling(header.Duration / header.Timescale);
                    // the proto field is a uint32, which would wrap a larger value from a corrupt v1 box
                    if (rounded <= uint.MaxValue)
                    {
                        seconds = (uint)rounded;
                    }
                }

                foreach (var trak in moovChildren.Where(b => b.Type == "trak"))
                {
                    var trakChildren = await AudioDurationUtil.ReadMp4Boxes(source, trak.Start, trak.End, budget).ConfigureAwait(false);
                    var mdia = trakChildren.Where(b => b.Type == "mdia").Select(b => (Mp4Box?)b).FirstOrDefault();
                    Mp4Box? hdlr = null;
                    if (mdia is { } mdiaBox)
                    {
                        hdlr = (await AudioDurationUtil.ReadMp4Boxes(source, mdiaBox.Start, mdiaBox.End, budget).ConfigureAwait(false)).Where(b => b.Type == "hdlr").Select(b => (Mp4Box?)b).FirstOrDefault();
                    }

                    var tkhd = trakChildren.Where(b => b.Type == "tkhd").Select(b => (Mp4Box?)b).FirstOrDefault();
                    if (hdlr is not { } hdlrBox || tkhd is not { } tkhdBox)
                    {
                        continue;
                    }

                    var handler = await AudioDurationUtil.ReadMp4BoxData(source, hdlrBox, 12).ConfigureAwait(false);
                    if (handler.Length < 12 || System.Text.Encoding.Latin1.GetString(handler, 8, 4) != "vide")
                    {
                        continue;
                    }

                    var data = await AudioDurationUtil.ReadMp4BoxData(source, tkhdBox, 96).ConfigureAwait(false);
                    if (data.Length == 0)
                    {
                        continue;
                    }

                    var isV1 = data[0] == 1;
                    var matrixOffset = isV1 ? 52 : 40;
                    if ((data[0] != 0 && !isV1) || data.Length < matrixOffset + 44)
                    {
                        continue;
                    }

                    // width and height follow the 3x3 matrix, as 16.16 fixed point
                    var w = (uint)Math.Floor(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(matrixOffset + 36, 4)) / 65536.0 + 0.5);
                    var h = (uint)Math.Floor(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(matrixOffset + 40, 4)) / 65536.0 + 0.5);
                    if (w == 0 || h == 0)
                    {
                        continue;
                    }

                    // phones record portrait video as landscape plus a 90/270 degree rotation matrix, which zeroes the
                    // matrix's a and d entries; the display size is then the stored one swapped
                    var isRotated = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(matrixOffset, 4)) == 0
                        && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(matrixOffset + 16, 4)) == 0;
                    width = isRotated ? h : w;
                    height = isRotated ? w : h;
                    break;
                }

                return seconds is > 0 || width is > 0 ? new VideoMetadata(seconds, width, height) : null;
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException)
            {
                return null;
            }
        }
    }
}
