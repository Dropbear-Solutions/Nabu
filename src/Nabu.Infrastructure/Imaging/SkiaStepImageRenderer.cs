using System.Security.Cryptography;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using SkiaSharp;

namespace Nabu.Infrastructure.Imaging;

/// <summary>
/// PRV-02 and IMG-08 with SkiaSharp: blur regions are destroyed, the highlight is drawn, then the crop is applied.
/// </summary>
/// <remarks>
/// A plain Gaussian blur or pixelation of text can sometimes be reversed by matching candidate text against the
/// result. Each blur region is therefore reduced to coarse block averages (at least 12 pixels a block), the averages
/// are quantised and jittered with random noise, and only then smoothed. No original pixel survives, and the output
/// differs on every render, so there is nothing stable to match against.
/// </remarks>
public sealed class SkiaStepImageRenderer : IStepImageRenderer
{
    /// <summary>Orange 500: visible on light and dark interfaces.</summary>
    public static readonly SKColor HighlightColor = new(0xF9, 0x73, 0x16);

    private const long MaxPixels = 60_000_000;
    private const int MinBlock = 12;
    private const int MaxBlock = 48;
    private const int QuantumStep = 16;
    private const int NoiseAmplitude = 6;

    public int Version => 1;

    public async Task<ProcessedImage> RenderAsync(Stream original, StepView view, StepRenderOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(options);

        using var buffer = new MemoryStream();
        await original.CopyToAsync(buffer, cancellationToken);
        using var data = SKData.CreateCopy(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        using var codec = SKCodec.Create(data) ?? throw new InvalidImageException("The image could not be read.");
        if ((long)codec.Info.Width * codec.Info.Height > MaxPixels)
        {
            throw new InvalidImageException("The image is too large.");
        }

        using var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            throw new InvalidImageException("The image could not be read.");
        }

        var layers = view.Normalize(bitmap.Width, bitmap.Height);
        using (var canvas = new SKCanvas(bitmap))
        {
            // PRV-02 and PRV-03 (ADR 0043): what people blurred and what the detectors found, reviewed or not.
            foreach (var region in layers.BlurredRegions)
            {
                Obscure(bitmap, canvas, region);
            }

            // IMG-04 to IMG-06 (ADR 0055): annotations over the blurs, under the highlight.
            AnnotationPainter.Draw(canvas, layers.Annotations, bitmap.Width, bitmap.Height);

            if (layers is { HighlightVisible: true, Highlight: { } highlight })
            {
                DrawHighlight(canvas, highlight, bitmap.Width, bitmap.Height);
            }

            canvas.Flush();
        }

        var crop = layers.Crop ?? new ImageRect(0, 0, bitmap.Width, bitmap.Height);
        var scale = options.MaxWidth is { } maxWidth && crop.Width > maxWidth ? (double)maxWidth / crop.Width : 1d;
        var width = Math.Max(1, (int)Math.Round(crop.Width * scale));
        var height = Math.Max(1, (int)Math.Round(crop.Height * scale));

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidImageException("The image could not be processed.");
        using (var image = SKImage.FromBitmap(bitmap))
        {
            var sampling = scale < 1 ? new SKSamplingOptions(SKCubicResampler.Mitchell) : new SKSamplingOptions(SKFilterMode.Nearest);
            surface.Canvas.DrawImage(image, SKRect.Create(crop.X, crop.Y, crop.Width, crop.Height), SKRect.Create(width, height), sampling);
        }

        using var snapshot = surface.Snapshot();
        return SkiaEncoding.Encode(snapshot, ImageOutputFormat.WebP, options.Quality, options.Lossless);
    }

    /// <summary>Replaces <paramref name="region"/> with smoothed, quantised, noisy block averages of itself.</summary>
    internal static void Obscure(SKBitmap bitmap, SKCanvas canvas, ImageRect region)
    {
        var block = Math.Clamp(Math.Min(region.Width, region.Height) / 2, MinBlock, MaxBlock);
        var columns = (region.Width + block - 1) / block;
        var rows = (region.Height + block - 1) / block;

        using var averages = new SKBitmap(new SKImageInfo(columns, rows, SKColorType.Rgba8888, SKAlphaType.Premul));
        var source = bitmap.GetPixelSpan();
        var target = averages.GetPixelSpan();
        var stride = bitmap.RowBytes;
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                long r = 0, g = 0, b = 0, count = 0;
                var top = region.Y + (row * block);
                var left = region.X + (column * block);
                var bottom = Math.Min(top + block, region.Bottom);
                var right = Math.Min(left + block, region.Right);
                for (var y = top; y < bottom; y++)
                {
                    var offset = (y * stride) + (left * 4);
                    for (var x = left; x < right; x++, offset += 4)
                    {
                        r += source[offset];
                        g += source[offset + 1];
                        b += source[offset + 2];
                        count++;
                    }
                }

                var index = ((row * columns) + column) * 4;
                target[index] = Scramble(r / count);
                target[index + 1] = Scramble(g / count);
                target[index + 2] = Scramble(b / count);
                target[index + 3] = 255;
            }
        }

        using var smooth = SKSurface.Create(new SKImageInfo(region.Width, region.Height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidImageException("The image could not be processed.");
        using (var blocks = SKImage.FromBitmap(averages))
        {
            smooth.Canvas.DrawImage(blocks, SKRect.Create(columns, rows), SKRect.Create(columns * block, rows * block), new SKSamplingOptions(SKFilterMode.Linear));
        }

        using var smoothed = smooth.Snapshot();
        var sigma = block / 2f;
        using var paint = new SKPaint
        {
            BlendMode = SKBlendMode.Src,
            ImageFilter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp, null),
        };
        canvas.Save();
        canvas.ClipRect(SKRect.Create(region.X, region.Y, region.Width, region.Height));
        canvas.DrawImage(smoothed, region.X, region.Y, new SKSamplingOptions(SKFilterMode.Linear), paint);
        canvas.Restore();
    }

    private static byte Scramble(long average)
    {
        var quantised = (average / QuantumStep * QuantumStep) + (QuantumStep / 2);
        return (byte)Math.Clamp(quantised + RandomNumberGenerator.GetInt32(-NoiseAmplitude, NoiseAmplitude + 1), 0, 255);
    }

    private static void DrawHighlight(SKCanvas canvas, ImageRect highlight, int imageWidth, int imageHeight)
    {
        var stroke = Math.Max(3f, Math.Min(imageWidth, imageHeight) / 300f);
        var padding = stroke;
        var rect = SKRect.Create(highlight.X - padding, highlight.Y - padding, highlight.Width + (2 * padding), highlight.Height + (2 * padding));
        using var paint = new SKPaint
        {
            Color = HighlightColor,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = stroke,
        };
        canvas.DrawRoundRect(rect, stroke * 2, stroke * 2, paint);
    }
}
