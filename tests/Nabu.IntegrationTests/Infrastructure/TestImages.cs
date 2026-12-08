using SkiaSharp;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>Small generated images for upload tests.</summary>
public static class TestImages
{
    /// <summary>A PNG of one colour unlike any other test image's, so it is stored as a file of its own (ADR 0027).</summary>
    public static byte[] UniquePng(int width = 320, int height = 200)
    {
        var colour = System.Security.Cryptography.RandomNumberGenerator.GetBytes(3);
        return Png(width, height, new SKColor(colour[0], colour[1], colour[2]));
    }

    /// <summary>
    /// PRV-10: a white screenshot with these lines of black text, one every 60 pixels from the top, at a size OCR reads
    /// reliably. Returns the image and the left edge and baseline of each line.
    /// </summary>
    public static byte[] WithText(int width, int height, params string[] lines)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.White);
        using (var canvas = new SKCanvas(bitmap))
        using (var typeface = SKTypeface.FromFamilyName("DejaVu Sans") ?? SKTypeface.Default)
        using (var font = new SKFont(typeface, 26))
        using (var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true })
        {
            for (var i = 0; i < lines.Length; i++)
            {
                canvas.DrawText(lines[i], 40, 60 + (i * 60), SKTextAlign.Left, font, paint);
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static byte[] Png(int width = 320, int height = 200, SKColor? color = null)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color ?? SKColors.CornflowerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
