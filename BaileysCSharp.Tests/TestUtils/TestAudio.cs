using System.Buffers.Binary;
using System.Text;

namespace BaileysCSharp.Tests.TestUtils
{
    /// <summary>Builds minimal audio files, with only the headers the duration reader looks at filled in (upstream <c>TestUtils/audio.ts</c>).</summary>
    internal static class TestAudio
    {
        public static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        public static byte[] Latin1(string text) => Encoding.Latin1.GetBytes(text);

        public static byte[] Repeat(int count, Func<byte[]> make) => Concat(Enumerable.Range(0, count).Select(_ => make()).ToArray());

        // ---------------------------------------------------------------- Ogg

        private static readonly uint[] OggCrcTable = Enumerable.Range(0, 256).Select(i =>
        {
            var value = (uint)i << 24;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 0x80000000) != 0 ? (value << 1) ^ 0x04c11db7 : value << 1;
            }

            return value;
        }).ToArray();

        private static uint OggCrc(byte[] data)
        {
            uint crc = 0;
            foreach (var b in data)
            {
                crc = (crc << 8) ^ OggCrcTable[((crc >> 24) ^ b) & 0xff];
            }

            return crc;
        }

        /// <summary>One Ogg page holding <paramref name="payload"/> as a single packet (or the start of one, if longer than 255 * 254 bytes). A granule of -1 means no packet ends on the page.</summary>
        public static byte[] OggPage(byte[] payload, long granule, uint serial = 0x1234, uint sequence = 0, byte headerType = 0, bool badCrc = false)
        {
            var lacing = new List<byte>();
            var left = payload.Length;
            while (left >= 255 && lacing.Count < 254)
            {
                lacing.Add(255);
                left -= 255;
            }

            lacing.Add((byte)Math.Min(left, 255));
            var header = new byte[27 + lacing.Count];
            Latin1("OggS").CopyTo(header, 0);
            header[5] = headerType;
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(6), granule);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(14), serial);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18), sequence);
            header[26] = (byte)lacing.Count;
            for (var i = 0; i < lacing.Count; i++) header[27 + i] = lacing[i];
            var page = Concat(header, payload.Take(lacing.Sum(v => v)).ToArray());
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), OggCrc(page) ^ (badCrc ? 1u : 0u));
            return page;
        }

        public static byte[] OpusHead(ushort preSkip)
        {
            var data = new byte[19];
            Latin1("OpusHead").CopyTo(data, 0);
            data[8] = 1; // version
            data[9] = 1; // channels
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), preSkip);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), 48000); // input sample rate, informational only
            return data;
        }

        public static byte[] VorbisIdentification(uint sampleRate)
        {
            var data = new byte[30];
            Latin1("\u0001vorbis").CopyTo(data, 0);
            data[11] = 2; // channels
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), sampleRate);
            return data;
        }

        /// <summary>A FLAC STREAMINFO block body.</summary>
        public static byte[] FlacStreamInfo(int sampleRate, long totalSamples)
        {
            var data = new byte[34];
            data[10] = (byte)((sampleRate >> 12) & 0xff);
            data[11] = (byte)((sampleRate >> 4) & 0xff);
            // low 4 bits of the sample rate, then channels - 1 (1) and bits per sample - 1 (15)
            data[12] = (byte)(((sampleRate & 0x0f) << 4) | (1 << 1) | 0);
            data[13] = (byte)((0x0f << 4) | (int)(totalSamples / 0x100000000L));
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(14), (uint)(totalSamples % 0x100000000L));
            return data;
        }

        public static byte[] OggFlacHead(int sampleRate)
            => Concat(Latin1("\u007fFLAC\u0001\u0000\u0000\u0001fLaC"), [0x80, 0, 0, 34], FlacStreamInfo(sampleRate, 0));

        /// <summary>An Ogg stream: the identification header page, a page of "audio", then a last page at <paramref name="lastGranule"/>.</summary>
        public static byte[] OggFile(byte[] head, long lastGranule, uint serial = 0x1234)
            => Concat(
                OggPage(head, 0, serial, headerType: 0x02),
                OggPage(Enumerable.Repeat((byte)1, 300).ToArray(), lastGranule / 2, serial, 1),
                OggPage(Enumerable.Repeat((byte)2, 200).ToArray(), lastGranule, serial, 2, 0x04));

        public static byte[] FlacFile(int sampleRate, long totalSamples)
            => Concat(Latin1("fLaC"), [0x80, 0, 0, 34], FlacStreamInfo(sampleRate, totalSamples), new byte[64]);

        // ---------------------------------------------------------------- WAV

        public static byte[] RiffChunk(string id, byte[] data, uint? declaredSize = null)
        {
            var header = new byte[8];
            Latin1(id).CopyTo(header, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), declaredSize ?? (uint)data.Length);
            return Concat(header, data, new byte[data.Length % 2]);
        }

        public static byte[] WavFmt(int sampleRate = 8000, int channels = 1, int bitsPerSample = 16)
        {
            var data = new byte[16];
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0), 1); // PCM
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), (uint)(sampleRate * channels * bitsPerSample / 8));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), (ushort)(channels * bitsPerSample / 8));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)bitsPerSample);
            return RiffChunk("fmt ", data);
        }

        public static byte[] WavFile(params byte[][] chunks)
        {
            var body = Concat(chunks);
            var header = new byte[12];
            Latin1("RIFF").CopyTo(header, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)(4 + body.Length));
            Latin1("WAVE").CopyTo(header, 8);
            return Concat(header, body);
        }

        // ---------------------------------------------------------------- MP3

        /// <summary>An ID3v2.3 tag with <paramref name="size"/> bytes of (zeroed) frames.</summary>
        public static byte[] Id3v2(int size)
        {
            byte[] header = [0x49, 0x44, 0x33, 3, 0, 0, 0, 0, 0, 0];
            header[6] = (byte)((size >> 21) & 0x7f);
            header[7] = (byte)((size >> 14) & 0x7f);
            header[8] = (byte)((size >> 7) & 0x7f);
            header[9] = (byte)(size & 0x7f);
            return Concat(header, new byte[size]);
        }

        /// <summary>An MPEG-1 Layer III frame at 128 kbps, 44.1 kHz, stereo: 417 bytes, 1152 samples.</summary>
        public static byte[] Mp3Frame(byte[]? body = null, int bitrateIndex = 9)
        {
            var frame = new byte[417];
            frame[0] = 0xff;
            frame[1] = 0xfb; // MPEG-1, Layer III, no CRC
            frame[2] = (byte)((bitrateIndex << 4) | (0 << 2)); // 44.1 kHz, no padding
            frame[3] = 0x00; // stereo
            body?.CopyTo(frame, 4);
            return frame;
        }

        /// <summary>The first frame of a VBR file, with a Xing (or Info) header giving the frame count.</summary>
        public static byte[] Mp3XingFrame(uint frames, string tag = "Xing")
        {
            // stereo MPEG-1 side info is 32 bytes
            var body = new byte[32 + 12];
            Latin1(tag).CopyTo(body, 32);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(36), 0x01);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(40), frames);
            return Mp3Frame(body);
        }

        public static byte[] Mp3VbriFrame(uint frames)
        {
            var body = new byte[32 + 18];
            Latin1("VBRI").CopyTo(body, 32);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(32 + 14), frames);
            return Mp3Frame(body);
        }

        // ---------------------------------------------------------------- AAC (ADTS)

        public const int Adts44100 = 4;

        /// <summary>An ADTS frame with <paramref name="payload"/> bytes of raw data in <paramref name="blocks"/> raw data blocks of 1024 samples.</summary>
        public static byte[] AdtsFrame(int sampleRateIndex = Adts44100, int payload = 100, int blocks = 1, int? declaredLength = null)
        {
            var length = declaredLength ?? 7 + payload;
            var header = new byte[7];
            header[0] = 0xff;
            header[1] = 0xf1; // MPEG-4, no CRC
            header[2] = (byte)((1 << 6) | (sampleRateIndex << 2)); // AAC LC
            header[3] = (byte)((2 << 6) | ((length >> 11) & 0x03)); // stereo
            header[4] = (byte)((length >> 3) & 0xff);
            header[5] = (byte)(((length & 0x07) << 5) | 0x1f);
            header[6] = (byte)(0xfc | (blocks - 1));
            return Concat(header, new byte[payload]);
        }

        // ---------------------------------------------------------------- AMR

        /// <summary>One AMR frame of the given frame type and total size.</summary>
        public static byte[] AmrFrame(int frameType, int size)
        {
            var frame = new byte[size];
            frame[0] = (byte)((frameType << 3) | 0x04);
            return frame;
        }

        /// <summary>An AMR-NB file of <paramref name="frames"/> frames of 12.2 kbps speech (32 bytes each).</summary>
        public static byte[] AmrNbFile(int frames) => Concat(Latin1("#!AMR\n"), Repeat(frames, () => AmrFrame(7, 32)));

        /// <summary>An AMR-WB file of <paramref name="frames"/> frames of 23.85 kbps speech (61 bytes each).</summary>
        public static byte[] AmrWbFile(int frames) => Concat(Latin1("#!AMR-WB\n"), Repeat(frames, () => AmrFrame(8, 61)));
    }
}
