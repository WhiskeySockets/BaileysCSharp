using BaileysCSharp.Core.Utils;
using BaileysCSharp.Tests.TestUtils;
using System.Buffers.Binary;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Port of upstream <c>audio-duration.test.ts</c> (v7.2.1): the built-in duration reader over a buffer, a file and a stream.</summary>
    public class AudioDurationTests
    {
        private static byte[] Rand(ref int seed, int length)
        {
            var data = new byte[length];
            for (var i = 0; i < length; i++)
            {
                seed = (seed * 1103515245 + 12345) & 0x7fffffff;
                data[i] = (byte)(seed & 0xff);
            }

            return data;
        }

        private static readonly List<string> TmpFiles = [];

        [OneTimeTearDown]
        public void Cleanup()
        {
            foreach (var file in TmpFiles) { try { File.Delete(file); } catch { /* best effort */ } }
        }

        private static string WriteTmp(byte[] content)
        {
            var path = Path.Combine(Path.GetTempPath(), $"test-audio-duration-{Guid.NewGuid():N}");
            File.WriteAllBytes(path, content);
            TmpFiles.Add(path);
            return path;
        }

        /// <summary>The duration read from a buffer, after checking a file path and a stream of the same bytes give the same.</summary>
        private static async Task<double?> DurationOf(byte[] content)
        {
            var fromBuffer = await MediaMessageUtil.GetAudioDuration(content);
            Assert.That(await MediaMessageUtil.GetAudioDuration(WriteTmp(content)), Is.EqualTo(fromBuffer), "file");
            using var stream = new MemoryStream(content);
            Assert.That(await MediaMessageUtil.GetAudioDuration(stream), Is.EqualTo(fromBuffer), "stream");
            return fromBuffer;
        }

        private static byte[] C(params byte[][] parts) => TestAudio.Concat(parts);
        private static byte[] Rep(int count, Func<byte[]> make) => TestAudio.Repeat(count, make);
        private static byte[] Sub(byte[] data, int length) => data.Take(length).ToArray();

        // ------------------------------------------------------------------ Ogg

        [Test]
        public async Task Ogg_Opus_LastGranuleMinusPreSkipAt48k()
            => Assert.That(await DurationOf(TestAudio.OggFile(TestAudio.OpusHead(312), (long)(312 + 48000 * 7.5))), Is.EqualTo(7.5));

        [Test]
        public async Task Ogg_Vorbis_UsesTheIdentificationSampleRate()
            => Assert.That(await DurationOf(TestAudio.OggFile(TestAudio.VorbisIdentification(44100), 44100 * 3)), Is.EqualTo(3));

        [Test]
        public async Task Ogg_Flac_UsesStreamInfoSampleRate()
            => Assert.That(await DurationOf(TestAudio.OggFile(TestAudio.OggFlacHead(16000), (long)(16000 * 2.25))), Is.EqualTo(2.25));

        [Test]
        public async Task Ogg_SkipsALastPageOnWhichNoPacketEnds()
        {
            var file = C(TestAudio.OggFile(TestAudio.OpusHead(0), 48000 * 4), TestAudio.OggPage(new byte[100], -1, sequence: 3));
            Assert.That(await DurationOf(file), Is.EqualTo(4));
        }

        [Test]
        public async Task Ogg_IgnoresOtherStreamsAndBadCrcPages()
        {
            var file = C(
                TestAudio.OggFile(TestAudio.OpusHead(0), 48000 * 4),
                TestAudio.OggPage(new byte[100], 48000L * 99, serial: 0x9999),
                TestAudio.OggPage(new byte[100], 48000L * 99, sequence: 3, badCrc: true));
            Assert.That(await DurationOf(file), Is.EqualTo(4));
        }

        [Test]
        public async Task Ogg_ReadsAFileCutOffInTheLastPage()
        {
            var file = TestAudio.OggFile(TestAudio.OpusHead(0), 48000 * 6);
            Assert.That(await DurationOf(Sub(file, file.Length - 50)), Is.EqualTo(3));
        }

        [Test]
        public async Task Ogg_UnknownCodecZeroRateOrGranuleBelowPreSkip_IsNull()
        {
            Assert.That(await DurationOf(TestAudio.OggFile(TestAudio.Latin1("Speex   "), 48000)), Is.Null);
            Assert.That(await DurationOf(TestAudio.OggFile(TestAudio.VorbisIdentification(0), 48000)), Is.Null);
            Assert.That(await DurationOf(TestAudio.OggFile(TestAudio.OpusHead(3840), 1000)), Is.Null);
        }

        [Test]
        public async Task Ogg_EveryGranuleMinusOne_IsNull()
        {
            var file = C(TestAudio.OggPage(TestAudio.OpusHead(0), -1, headerType: 0x02), TestAudio.OggPage(new byte[100], -1, sequence: 1));
            Assert.That(await DurationOf(file), Is.Null);
        }

        [Test]
        public async Task Ogg_TailStuffedWithFakePageHeaders_GivesUpQuickly()
        {
            var fake = Enumerable.Repeat((byte)0xff, 27 + 255).ToArray();
            TestAudio.Latin1("OggS").CopyTo(fake, 0);
            fake[4] = 0;
            fake[26] = 255;
            var file = C(TestAudio.OggFile(TestAudio.OpusHead(0), 48000), Rep(1000, () => fake));
            var started = DateTime.UtcNow;
            Assert.That(await MediaMessageUtil.GetAudioDuration(file), Is.Null);
            Assert.That((DateTime.UtcNow - started).TotalMilliseconds, Is.LessThan(2000));
        }

        // ------------------------------------------------------------------ MP4

        private static byte[] M4a(params byte[][] moovChildren)
            => C(TestMp4.Ftyp(), TestMp4.Box("mdat", new byte[512]), TestMp4.Box("moov", moovChildren));

        [Test]
        public async Task Mp4_PrefersTheEditList()
        {
            var file = M4a(TestMp4.Mvhd(1000, 7321),
                TestMp4.SoundTrak(media: TestMp4.Mdhd(48000, 351_408), edits: TestMp4.Elst([(7300, 1024)])));
            Assert.That(await DurationOf(file), Is.EqualTo(7.3));
        }

        [Test]
        public async Task Mp4_FallsBackToMdhdThenMvhd()
        {
            Assert.That(await DurationOf(M4a(TestMp4.Mvhd(1000, 9000), TestMp4.SoundTrak(media: TestMp4.Mdhd(44100, 88200)))), Is.EqualTo(2));
            Assert.That(await DurationOf(M4a(TestMp4.Mvhd(600, 1500), TestMp4.SoundTrak())), Is.EqualTo(2.5));
        }

        [Test]
        public async Task Mp4_ReadsTheSoundTrackNotAVideoTrack()
        {
            var file = M4a(TestMp4.Mvhd(1000, 10_000), TestMp4.Trak(TestMp4.Tkhd(640, 480), "vide"),
                TestMp4.SoundTrak(2, TestMp4.Mdhd(1000, 9500, 1)));
            Assert.That(await DurationOf(file), Is.EqualTo(9.5));
        }

        [Test]
        public async Task Mp4_FragmentedFile_ReadsMehd()
        {
            var file = M4a(TestMp4.Mvhd(1000, 0), TestMp4.SoundTrak(media: TestMp4.Mdhd(48000, 0)),
                TestMp4.Box("mvex", TestMp4.Mehd(4200), TestMp4.Trex(1, 1024)));
            Assert.That(await DurationOf(file), Is.EqualTo(4.2));
        }

        [Test]
        public async Task Mp4_FragmentedFile_SumsTheFragments()
        {
            var file = C(
                TestMp4.Ftyp(),
                TestMp4.Box("moov", TestMp4.Mvhd(1000, 0), TestMp4.SoundTrak(1, TestMp4.Mdhd(48000, 0)), TestMp4.Box("mvex", TestMp4.Trex(1, 1024))),
                TestMp4.Moof(durations: [1024, 1024, 960]),
                TestMp4.Box("mdat", new byte[64]),
                TestMp4.Moof(defaultDuration: 2048, count: 10),
                TestMp4.Moof(count: 20),
                TestMp4.Moof(trackId: 7, defaultDuration: 48000, count: 100));
            Assert.That(await DurationOf(file), Is.EqualTo((1024 + 1024 + 960 + 2048 * 10 + 1024 * 20) / 48000.0));
        }

        [Test]
        public async Task Mp4_TrunClaimingMoreSamplesThanItHolds_IsNull()
        {
            var file = C(TestMp4.Ftyp(),
                TestMp4.Box("moov", TestMp4.Mvhd(1000, 0), TestMp4.SoundTrak(media: TestMp4.Mdhd(48000, 0))),
                TestMp4.Moof(durations: [1024], declaredCount: 0xffffffff));
            Assert.That(await DurationOf(file), Is.Null);
        }

        [Test]
        public async Task Mp4_AbsurdEditCount_IsIgnored()
        {
            var file = M4a(TestMp4.Mvhd(1000, 9000),
                TestMp4.SoundTrak(media: TestMp4.Mdhd(1000, 3000), edits: TestMp4.Elst([(100, 0)], 0xffffffff)));
            Assert.That(await DurationOf(file), Is.EqualTo(3));
        }

        [Test]
        public async Task Mp4_BoxWithOversized64BitSize_IsNull()
        {
            var huge = TestMp4.LargeBox("moov", TestMp4.Mvhd(1000, 5000));
            BinaryPrimitives.WriteUInt64BigEndian(huge.AsSpan(8), 0x7fffffffffffffffUL);
            Assert.That(await DurationOf(C(TestMp4.Ftyp(), huge)), Is.Null);
        }

        [Test]
        public async Task Mp4_ZeroTimescale_IsNull()
            => Assert.That(await DurationOf(M4a(TestMp4.Mvhd(0, 5000))), Is.Null);

        [Test]
        public async Task Mp4_FileOfTinyBoxes_StopsListing()
        {
            var tiny = Convert.FromHexString("00000008667265650000000866726565");
            var file = C(TestMp4.Ftyp(), TestMp4.Box("moov", Rep(100_000, () => tiny)));
            Assert.That(await DurationOf(file), Is.Null);
        }

        // ------------------------------------------------------------------ MP3

        [Test]
        public async Task Mp3_Xing()
            => Assert.That(await DurationOf(C(TestAudio.Mp3XingFrame(300), Rep(5, () => TestAudio.Mp3Frame()))), Is.EqualTo(300 * 1152 / 44100.0).Within(1e-6));

        [Test]
        public async Task Mp3_InfoAfterId3()
            => Assert.That(await DurationOf(C(TestAudio.Id3v2(2000), TestAudio.Mp3XingFrame(100, "Info"), TestAudio.Mp3Frame(), TestAudio.Mp3Frame())), Is.EqualTo(100 * 1152 / 44100.0).Within(1e-6));

        [Test]
        public async Task Mp3_Vbri()
            => Assert.That(await DurationOf(C(TestAudio.Mp3VbriFrame(250), TestAudio.Mp3Frame(), TestAudio.Mp3Frame())), Is.EqualTo(250 * 1152 / 44100.0).Within(1e-6));

        [Test]
        public async Task Mp3_NoHeader_EstimatesFromSizeAndBitrate()
        {
            var frames = Rep(100, () => TestAudio.Mp3Frame());
            var id3v1 = C(TestAudio.Latin1("TAG"), new byte[125]);
            Assert.That(await DurationOf(C(TestAudio.Id3v2(500), frames, id3v1)), Is.EqualTo(frames.Length * 8 / 128_000.0).Within(1e-6));
        }

        [Test]
        public async Task Mp3_FindsFirstFrameAfterJunk()
        {
            var file = C(TestAudio.Id3v2(100), Enumerable.Repeat((byte)0xff, 33).ToArray(), TestAudio.Mp3XingFrame(50), TestAudio.Mp3Frame());
            Assert.That(await DurationOf(file), Is.EqualTo(50 * 1152 / 44100.0).Within(1e-6));
        }

        [Test]
        public async Task Mp3_FreeBitrateAndLoneSync_AreNull()
        {
            Assert.That(await DurationOf(Rep(3, () => TestAudio.Mp3Frame(bitrateIndex: 0))), Is.Null);
            Assert.That(await DurationOf(C(TestAudio.Mp3Frame(), Enumerable.Repeat((byte)0x11, 5000).ToArray())), Is.Null);
        }

        [Test]
        public async Task Mp3_Id3LargerThanTheFile_IsNull()
        {
            var tag = TestAudio.Id3v2(0);
            for (var i = 6; i < 10; i++) tag[i] = 0x7f;
            Assert.That(await DurationOf(C(tag, TestAudio.Mp3Frame())), Is.Null);
        }

        // ------------------------------------------------------------------ ADTS

        [Test]
        public async Task Adts_CountsFramesOf1024SamplesPerBlock()
        {
            var file = C(Rep(40, () => TestAudio.AdtsFrame()), TestAudio.AdtsFrame(blocks: 4));
            Assert.That(await DurationOf(file), Is.EqualTo((40 + 4) * 1024 / 44100.0).Within(1e-9));
        }

        [Test]
        public async Task Adts_SkipsAnId3Tag()
            => Assert.That(await DurationOf(C(TestAudio.Id3v2(64), Rep(10, () => TestAudio.AdtsFrame(sampleRateIndex: 3)))), Is.EqualTo(10 * 1024 / 48000.0).Within(1e-9));

        [Test]
        public async Task Adts_StopsAtABadFrameLengthOrACutFrame()
        {
            var file = C(Rep(5, () => TestAudio.AdtsFrame()), TestAudio.AdtsFrame(declaredLength: 0), Rep(5, () => TestAudio.AdtsFrame()));
            Assert.That(await DurationOf(file), Is.EqualTo(5 * 1024 / 44100.0).Within(1e-9));
            var cut = Rep(5, () => TestAudio.AdtsFrame());
            Assert.That(await DurationOf(Sub(cut, cut.Length - 1)), Is.EqualTo(4 * 1024 / 44100.0).Within(1e-9));
        }

        [Test]
        public async Task Adts_InvalidSampleRateIndex_IsNull()
            => Assert.That(await DurationOf(Rep(5, () => TestAudio.AdtsFrame(sampleRateIndex: 13))), Is.Null);

        [Test]
        public async Task Adts_EstimatesTheRestOfAFileWithMoreFramesThanItWalks()
        {
            var file = Rep(1500, () => Rep(1000, () => TestAudio.AdtsFrame(payload: 0)));
            var duration = await MediaMessageUtil.GetAudioDuration(file);
            Assert.That(duration, Is.EqualTo(1_500_000 * 1024 / 44100.0).Within(1e-3));
        }

        // ------------------------------------------------------------------ WAV

        [Test]
        public async Task Wav_DividesDataSizeByByteRate()
        {
            var file = TestAudio.WavFile(TestAudio.WavFmt(8000), TestAudio.RiffChunk("LIST", new byte[31]), TestAudio.RiffChunk("data", new byte[16000 * 3]));
            Assert.That(await DurationOf(file), Is.EqualTo(3));
        }

        [Test]
        public async Task Wav_UnsetOrOversizedDataSize_UsesBytesPresent()
        {
            Assert.That(await DurationOf(TestAudio.WavFile(TestAudio.WavFmt(8000), TestAudio.RiffChunk("data", new byte[8000], 0xffffffff))), Is.EqualTo(0.5));
            Assert.That(await DurationOf(TestAudio.WavFile(TestAudio.WavFmt(8000), TestAudio.RiffChunk("data", new byte[8000], 0))), Is.EqualTo(0.5));
        }

        [Test]
        public async Task Wav_ZeroByteRateOrMissingFmt_IsNull()
        {
            var zeroRate = TestAudio.WavFmt(8000);
            BinaryPrimitives.WriteUInt32LittleEndian(zeroRate.AsSpan(16), 0);
            Assert.That(await DurationOf(TestAudio.WavFile(zeroRate, TestAudio.RiffChunk("data", new byte[800]))), Is.Null);
            Assert.That(await DurationOf(TestAudio.WavFile(TestAudio.RiffChunk("data", new byte[800]))), Is.Null);
        }

        // ------------------------------------------------------------------ AMR

        [Test]
        public async Task Amr_Counts20msFrames()
        {
            Assert.That(await DurationOf(TestAudio.AmrNbFile(250)), Is.EqualTo(5).Within(1e-9));
            Assert.That(await DurationOf(TestAudio.AmrWbFile(100)), Is.EqualTo(2).Within(1e-9));
        }

        [Test]
        public async Task Amr_CountsSilenceAndNoDataFrames()
        {
            var file = C(TestAudio.AmrNbFile(10), TestAudio.AmrFrame(8, 6), TestAudio.AmrFrame(15, 1), TestAudio.AmrFrame(15, 1));
            Assert.That(await DurationOf(file), Is.EqualTo(0.26).Within(1e-9));
        }

        [Test]
        public async Task Amr_StopsAtTheFirstNonHeaderByte()
            => Assert.That(await DurationOf(C(TestAudio.AmrNbFile(10), Enumerable.Repeat((byte)0xff, 320).ToArray())), Is.EqualTo(0.2).Within(1e-9));

        // ------------------------------------------------------------------ FLAC

        [Test]
        public async Task Flac_TotalSamplesOverSampleRate()
            => Assert.That(await DurationOf(TestAudio.FlacFile(44100, 44100L * 61)), Is.EqualTo(61));

        [Test]
        public async Task Flac_UnknownTotal_IsNull()
            => Assert.That(await DurationOf(TestAudio.FlacFile(44100, 0)), Is.Null);

        // ------------------------------------------------------------------ any input

        [Test]
        public async Task UnknownFormatAndEmptyInput_AreNull()
        {
            Assert.That(await DurationOf(TestAudio.Latin1("%PDF-1.7 not audio at all")), Is.Null);
            Assert.That(await MediaMessageUtil.GetAudioDuration(Array.Empty<byte>()), Is.Null);
        }

        [Test]
        public async Task NeverThrowsOnRandomBytesOrTruncations()
        {
            var seed = 42;
            for (var i = 0; i < 200; i++)
            {
                var duration = await MediaMessageUtil.GetAudioDuration(Rand(ref seed, 1 + i * 37 % 3000));
                Assert.That(duration == null || (double.IsFinite(duration.Value) && duration > 0));
            }

            byte[][] valid =
            [
                TestAudio.OggFile(TestAudio.OpusHead(312), 48000 * 2),
                C(TestMp4.Ftyp(), TestMp4.Box("moov", TestMp4.Mvhd(1000, 5000), TestMp4.SoundTrak(edits: TestMp4.Elst([(5000, 0)])))),
                C(TestAudio.Id3v2(20), TestAudio.Mp3XingFrame(10), TestAudio.Mp3Frame()),
                Rep(10, () => TestAudio.AdtsFrame()),
                TestAudio.WavFile(TestAudio.WavFmt(), TestAudio.RiffChunk("data", new byte[1600])),
                TestAudio.AmrWbFile(10),
                TestAudio.FlacFile(8000, 8000),
            ];
            foreach (var file in valid)
            {
                for (var length = 0; length < file.Length; length += 7)
                {
                    var duration = await MediaMessageUtil.GetAudioDuration(Sub(file, length));
                    Assert.That(duration == null || (double.IsFinite(duration.Value) && duration > 0));
                }
            }
        }

        private sealed class CountingStream(byte[] head, int chunks) : Stream
        {
            private int position;
            public long BytesRead;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (position < head.Length)
                {
                    var n = Math.Min(count, head.Length - position);
                    Array.Copy(head, position, buffer, offset, n);
                    position += n;
                    return n;
                }

                if (BytesRead >= (long)chunks * 1024 * 1024) return 0;
                var size = count;
                BytesRead += size;
                Array.Clear(buffer, offset, size);
                return size;
            }
        }

        [Test]
        public async Task StreamPast64MiB_StopsReadingAndIsNull()
        {
            using var stream = new CountingStream(TestAudio.AmrNbFile(1), 100);
            Assert.That(await MediaMessageUtil.GetAudioDuration(stream), Is.Null);
            Assert.That(stream.BytesRead, Is.LessThan(70L * 1024 * 1024));
        }

        [Test]
        public void MissingFile_Throws()
            => Assert.ThrowsAsync<FileNotFoundException>(async () => await MediaMessageUtil.GetAudioDuration(Path.Combine(Path.GetTempPath(), "no-such-audio-file.ogg")));
    }
}
