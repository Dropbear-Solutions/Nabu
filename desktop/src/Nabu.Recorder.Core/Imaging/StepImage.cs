using System.Security.Cryptography;
using Nabu.Recorder.Core.Geometry;
using SkiaSharp;

namespace Nabu.Recorder.Core.Imaging;

/// <summary>
/// DSK-03, DSK-07 (ADR 0068): turns a captured frame into the PNG a step keeps: cut to what the capture mode shows, with
/// what must stay on the computer blurred first. The blur is the server's (ADR 0011, <c>SkiaStepImageRenderer</c>):
/// each region becomes coarse block averages, quantised and jittered with noise, then smoothed, so no original pixel
/// survives and nothing stable is left to match text against. Only the blurred PNG leaves this class.
/// </summary>
public static class StepImage
{
    private const int MinBlock = 12;
    private const int MaxBlock = 48;
    private const int QuantumStep = 16;
    private const int NoiseAmplitude = 6;

    /// <summary>The largest frame accepted: a 7680 x 4320 monitor with room to spare.</summary>
    public const long MaxPixels = 60_000_000;

    /// <summary>
    /// The step's PNG from a frame of BGRA pixels (as Windows.Graphics.Capture gives them, <paramref name="rowPitch"/>
    /// bytes a row): cut to <paramref name="crop"/> (relative to the frame), blacked out in <paramref name="blackout"/>,
    /// then blurred in <paramref name="blur"/> (both relative to the cut image). DSK-07: the blacked-out parts (excluded
    /// apps' windows) are overwritten as soon as they are copied, before a blur could mix their pixels into others.
    /// </summary>
    public static byte[] FromBgra(ReadOnlySpan<byte> pixels, int width, int height, int rowPitch, PixelRect crop, IReadOnlyList<PixelRect> blur, IReadOnlyList<PixelRect>? blackout = null)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels || rowPitch < width * 4 || pixels.Length < ((long)rowPitch * (height - 1)) + (width * 4))
        {
            throw new ArgumentException("The frame's size does not match its pixels.", nameof(pixels));
        }

        var visible = crop.Intersect(new PixelRect(0, 0, width, height));
        if (visible.IsEmpty)
        {
            throw new ArgumentException("The crop is outside the frame.", nameof(crop));
        }

        using var bitmap = new SKBitmap(new SKImageInfo(visible.Width, visible.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var target = bitmap.GetPixelSpan();
        for (var row = 0; row < visible.Height; row++)
        {
            var source = pixels.Slice(((visible.Y + row) * rowPitch) + (visible.X * 4), visible.Width * 4);
            source.CopyTo(target.Slice(row * bitmap.RowBytes, visible.Width * 4));
        }

        // Captured frames are opaque; the alpha byte of some frames is not.
        for (var i = 3; i < target.Length; i += 4)
        {
            target[i] = 255;
        }

        Blackout(target, bitmap.RowBytes, new PixelRect(0, 0, visible.Width, visible.Height), blackout ?? []);
        return Encode(bitmap, blur);
    }

    /// <summary>Sets every pixel of <paramref name="regions"/> (cut to <paramref name="bounds"/>) to opaque black.</summary>
    private static void Blackout(Span<byte> pixels, int rowBytes, PixelRect bounds, IReadOnlyList<PixelRect> regions)
    {
        foreach (var region in regions)
        {
            var visible = region.Intersect(bounds);
            for (var row = visible.Y; row < visible.Bottom; row++)
            {
                var line = pixels.Slice((row * rowBytes) + (visible.X * 4), visible.Width * 4);
                line.Clear();
                for (var i = 3; i < line.Length; i += 4)
                {
                    line[i] = 255;
                }
            }
        }
    }

    /// <summary>A PNG with <paramref name="blur"/> (relative to it) blurred, as a new PNG.</summary>
    public static byte[] BlurPng(byte[] png, IReadOnlyList<PixelRect> blur)
    {
        ArgumentNullException.ThrowIfNull(png);
        using var decoded = SKBitmap.Decode(png) ?? throw new ArgumentException("The image could not be read.", nameof(png));
        using var bitmap = decoded.ColorType == SKColorType.Bgra8888 ? decoded.Copy() : decoded.Copy(SKColorType.Bgra8888);
        return Encode(bitmap, blur);
    }

    private static byte[] Encode(SKBitmap bitmap, IReadOnlyList<PixelRect> blur)
    {
        ArgumentNullException.ThrowIfNull(blur);
        var bounds = new PixelRect(0, 0, bitmap.Width, bitmap.Height);
        using (var canvas = new SKCanvas(bitmap))
        {
            foreach (var region in blur)
            {
                var visible = region.Intersect(bounds);
                if (!visible.IsEmpty)
                {
                    Obscure(bitmap, canvas, visible);
                }
            }

            canvas.Flush();
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Replaces <paramref name="region"/> with smoothed, quantised, noisy block averages of itself.</summary>
    internal static void Obscure(SKBitmap bitmap, SKCanvas canvas, PixelRect region)
    {
        var block = Math.Clamp(Math.Min(region.Width, region.Height) / 2, MinBlock, MaxBlock);
        var columns = (region.Width + block - 1) / block;
        var rows = (region.Height + block - 1) / block;

        using var averages = new SKBitmap(new SKImageInfo(columns, rows, bitmap.ColorType, SKAlphaType.Premul));
        var source = bitmap.GetPixelSpan();
        var target = averages.GetPixelSpan();
        var stride = bitmap.RowBytes;
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                long c0 = 0, c1 = 0, c2 = 0, count = 0;
                var top = region.Y + (row * block);
                var left = region.X + (column * block);
                var bottom = Math.Min(top + block, region.Bottom);
                var right = Math.Min(left + block, region.Right);
                for (var y = top; y < bottom; y++)
                {
                    var offset = (y * stride) + (left * 4);
                    for (var x = left; x < right; x++, offset += 4)
                    {
                        c0 += source[offset];
                        c1 += source[offset + 1];
                        c2 += source[offset + 2];
                        count++;
                    }
                }

                var index = (row * averages.RowBytes) + (column * 4);
                target[index] = Scramble(c0 / count);
                target[index + 1] = Scramble(c1 / count);
                target[index + 2] = Scramble(c2 / count);
                target[index + 3] = 255;
            }
        }

        // Nothing of the region survives the block averages; the original is overwritten before smoothing.
        using (var paint = new SKPaint { Color = SKColors.Black, BlendMode = SKBlendMode.Src })
        {
            canvas.DrawRect(SKRect.Create(region.X, region.Y, region.Width, region.Height), paint);
        }

        using var smooth = SKSurface.Create(new SKImageInfo(region.Width, region.Height, bitmap.ColorType, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("The image could not be processed.");
        using (var blocks = SKImage.FromBitmap(averages))
        {
            smooth.Canvas.DrawImage(blocks, SKRect.Create(columns, rows), SKRect.Create(columns * block, rows * block), new SKSamplingOptions(SKFilterMode.Linear));
        }

        using var smoothed = smooth.Snapshot();
        var sigma = block / 2f;
        using var blurPaint = new SKPaint
        {
            BlendMode = SKBlendMode.Src,
            ImageFilter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp, null),
        };
        canvas.Save();
        canvas.ClipRect(SKRect.Create(region.X, region.Y, region.Width, region.Height));
        canvas.DrawImage(smoothed, region.X, region.Y, new SKSamplingOptions(SKFilterMode.Linear), blurPaint);
        canvas.Restore();
    }

    private static byte Scramble(long average)
    {
        var quantised = (average / QuantumStep * QuantumStep) + (QuantumStep / 2);
        return (byte)Math.Clamp(quantised + RandomNumberGenerator.GetInt32(-NoiseAmplitude, NoiseAmplitude + 1), 0, 255);
    }
}
