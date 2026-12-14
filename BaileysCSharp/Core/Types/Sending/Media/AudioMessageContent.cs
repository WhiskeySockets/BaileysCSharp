using Proto;
using SkiaSharp;
using System.Diagnostics;
using static Proto.Message.Types;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace BaileysCSharp.Core.Types.Sending.Media
{
    public class AudioMessageContent : AnyMediaMessageContent
    {
        private MemoryStream audio;

        public AudioMessageContent()
        {
            Property = "AudioMessage";
        }

        public string Caption { get; set; }
        public byte[] JpegThumbnail { get; set; }
        public uint Seconds { get; set; }
        public ulong FileLength { get; set; }
        public string Mimetype { get; set; }
        public bool Ptt { get; private set; }

        public Stream Audio
        {
            get => audio;

            set => OnLoadImage(value);
        }

        private void OnLoadImage(Stream value)
        {
            Ptt = false;
            if (value is MemoryStream memoryStream)
            {
                audio = memoryStream;
            }
            else
            {
                audio = new MemoryStream();
                value.CopyTo(audio);
            }
            audio.Position = 0;
            FileLength = (ulong)audio.Length;
        }

        public override async Task Process()
        {
            // read from the container and frame headers, without decoding (no ffprobe needed); stays 0 when the format is not recognised
            var duration = await Utils.MediaMessageUtil.GetAudioDuration(audio.ToArray()).ConfigureAwait(false);
            if (duration is { } seconds)
            {
                Seconds = (uint)seconds;
            }


            if (Ptt)
            {
                //TODO Ptt


            }
        }

        public override IMediaMessage ToMediaMessage()
        {
            var image = new AudioMessage()
            {
                ContextInfo = ContextInfo,
                Mimetype = Mimetype ?? "audio/mp4",
                MediaKeyTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Seconds = Seconds,
                Ptt = Ptt
            };
            return image;
        }
    }
}
