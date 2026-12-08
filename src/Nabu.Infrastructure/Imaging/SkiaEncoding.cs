using Nabu.Core.Imaging;
using SkiaSharp;

namespace Nabu.Infrastructure.Imaging;

/// <summary>Encodes a Skia image as WebP (lossy or lossless) or PNG.</summary>
internal static class SkiaEncoding
{
    public static ProcessedImage Encode(SKImage image, ImageOutputFormat format, int quality, bool lossless)
    {
        if (format == ImageOutputFormat.Png)
        {
            using var png = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidImageException("The image could not be processed.");
            return new ProcessedImage(png.ToArray(), image.Width, image.Height, "png", "image/png");
        }

        using var pixels = image.PeekPixels() ?? throw new InvalidImageException("The image could not be processed.");
        var webpOptions = new SKWebpEncoderOptions(lossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy, Math.Clamp(quality, 0, 100));
        using var webp = pixels.Encode(webpOptions) ?? throw new InvalidImageException("The image could not be processed.");
        return new ProcessedImage(webp.ToArray(), image.Width, image.Height, "webp", "image/webp");
    }
}
