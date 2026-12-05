using SkiaSharp;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Baileys <c>extractImageThumb</c>: JPEG thumbnail of an image, scaled to a width, with the original dimensions.</summary>
    internal static class ImageThumbnailUtil
    {
        internal readonly record struct Thumbnail(byte[] Buffer, int Width, int Height);

        /// <summary>
        /// Decodes <paramref name="image"/> and encodes it as JPEG (quality 50) <paramref name="width"/> px wide, keeping the aspect ratio. Images
        /// already narrower than <paramref name="width"/> are not enlarged. <see cref="Thumbnail.Width"/>/<see cref="Thumbnail.Height"/> are the original size.
        /// </summary>
        internal static Thumbnail ExtractImageThumb(byte[] image, int width)
        {
            using var bitmap = SKBitmap.Decode(image) ?? throw new InvalidDataException("not a decodable image");
            var targetWidth = Math.Min(width, bitmap.Width);
            var targetHeight = Math.Max(1, (int)Math.Round(bitmap.Height * (double)targetWidth / bitmap.Width));

            using var resized = targetWidth == bitmap.Width ? bitmap.Copy() : bitmap.Resize(new SKImageInfo(targetWidth, targetHeight), SKFilterQuality.Medium);
            using var encoded = (resized ?? throw new InvalidDataException("could not resize image")).Encode(SKEncodedImageFormat.Jpeg, 50);
            return new Thumbnail(encoded.ToArray(), bitmap.Width, bitmap.Height);
        }

        internal static string SniffMimetype(byte[] data)
        {
            if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8) return "image/jpeg";
            if (data.Length >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return "image/png";
            if (data.Length >= 4 && data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46) return "image/gif";
            if (data.Length >= 12 && data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50) return "image/webp";
            return "image/jpeg";
        }
    }
}
