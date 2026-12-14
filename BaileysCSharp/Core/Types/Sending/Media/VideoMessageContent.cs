using BaileysCSharp.Core.Utils;
using FFMpegCore;
using Proto;
using System.Drawing;
using BaileysCSharp.Core.Types.Media;
using static Proto.Message.Types;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace BaileysCSharp.Core.Types.Sending.Media
{
    public class VideoMessageContent : AnyMediaMessageContent
    {
        private MemoryStream video;
        public VideoMessageContent()
        {
            Property = "VideoMessage";
        }

        public string Caption { get; set; }
        public byte[] JpegThumbnail { get; set; }
        /// <summary>Duration in seconds; read from the file when 0, as are <see cref="Width"/> and <see cref="Height"/>.</summary>
        public uint Seconds { get; set; }
        public uint Width { get; set; }
        public uint Height { get; set; }
        public ulong FileLength { get; set; }
        public string Mimetype { get; set; }
        public bool GifPlayback { get; set; }

        public Stream Video
        {
            get => video;

            set => OnLoadImage(value);
        }

        private void OnLoadImage(Stream value)
        {
            if (value is MemoryStream memoryStream)
            {
                video = memoryStream;
            }
            else
            {
                video = new MemoryStream();
                value.CopyTo(video);

            }
            video.Position = 0;
            FileLength = (ulong)video.Length;
        }

        public override async Task Process()
        {
            // without these the recipient sees no duration and a guessed bubble shape until the video downloads (#3083);
            // values the caller set win, and the dimensions are taken together (set one and the file's pair is not mixed in)
            if (Seconds != 0 && Width != 0 && Height != 0)
            {
                return;
            }

            var metadata = await Utils.MediaMessageUtil.GetVideoMetadata(video.ToArray()).ConfigureAwait(false);
            if (metadata is not { } found)
            {
                return;
            }

            if (Seconds == 0 && found.Seconds is { } seconds)
            {
                Seconds = seconds;
            }

            if (Width == 0 && Height == 0)
            {
                Width = found.Width ?? 0;
                Height = found.Height ?? 0;
            }
        }

        public override IMediaMessage ToMediaMessage()
        {
            var image = new VideoMessage()
            {
                ContextInfo = ContextInfo,
                Mimetype = Mimetype ?? "video/mp4",
                MediaKeyTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Seconds = Seconds,
                Width = Width,
                Height = Height,
                JpegThumbnail = JpegThumbnail.ToByteString(),
                ThumbnailDirectPath = ThumbnailDirectPath,
                ThumbnailEncSha256 = ThumbnailEncSha256.ToByteString(),
                ThumbnailSha256 = ThumbnailSha256.ToByteString(),
                GifPlayback = GifPlayback
            };
            return image;
        }

        internal MediaUploadData ExtractThumbnail()
        {
            byte[] copy = video.ToArray();
            video.Position = 0;
            var temp = Path.GetTempFileName();
            File.WriteAllBytes(temp, copy);
            var path = Path.GetDirectoryName(temp);
            var output = Path.Combine(path, $"{Guid.NewGuid()}.png");
            // FFMpeg.Snapshot is synchronous: the file is complete once it returns
            FFMpeg.Snapshot(temp, output, new Size(32, 32), TimeSpan.FromSeconds(1));
            if (!File.Exists(output))
            {
                File.Delete(temp);
                throw new FileNotFoundException("video thumbnail was not generated", output);
            }

            var buffer = File.ReadAllBytes(output);

            File.Delete(temp);
            File.Delete(output);


            JpegThumbnail = buffer;

            return new MediaUploadData()
            {
                Media = new MemoryStream(buffer),
            };
        }


        public string ThumbnailDirectPath { get; set; }
        public byte[] ThumbnailEncSha256 { get; set; }

        public byte[] ThumbnailSha256 { get; set; }

        internal void SetThumbnail(MediaUploadResult thumbnail, MediaEncryptResult thumbnailResult)
        {
            ThumbnailDirectPath = thumbnail.DirectPath;
            ThumbnailEncSha256 = thumbnailResult.FileEncSha256;
            ThumbnailSha256 = thumbnailResult.FileSha256;
        }
    }
}
