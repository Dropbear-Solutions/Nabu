using Microsoft.Extensions.Localization;
using Nabu.Core.Imaging;
using SkiaSharp;

namespace Nabu.Infrastructure.Imaging;

/// <summary>
/// Upload validation with SkiaSharp (MIT): the bytes must be PNG, JPEG or WebP by signature, the declared size is
/// checked before decoding (decompression bombs), and the image is decoded and re-encoded so no metadata or
/// trailing payload from the upload is ever stored or served.
/// </summary>
public sealed class SkiaImageProcessor(IStringLocalizer? localizer = null) : IImageProcessor
{
    /// <summary>L10N-01: the messages of <see cref="InvalidImageException"/> are shown to the person who uploaded the image.</summary>
    private readonly IStringLocalizer l = localizer ?? new Localization.NeutralStringLocalizer();

    public async Task<ProcessedImage> ProcessAsync(Stream input, ImageProcessingOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(options);
        var bytes = await ReadLimitedAsync(input, options.MaxInputBytes, cancellationToken);
        if (!HasSupportedSignature(bytes))
        {
            throw new InvalidImageException(l["Upload a PNG, JPEG or WebP image."]);
        }

        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new InvalidImageException(l["The image could not be read."]);
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > options.MaxInputPixels)
        {
            throw new InvalidImageException(l["The image is too large."]);
        }

        using var decoded = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var result = codec.GetPixels(decoded.Info, decoded.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            throw new InvalidImageException(l["The image could not be read."]);
        }

        using var oriented = Orient(decoded, codec.EncodedOrigin);
        var source = SKRectI.Create(0, 0, oriented.Width, oriented.Height);
        if (options.SquareCrop)
        {
            var side = Math.Min(oriented.Width, oriented.Height);
            source = SKRectI.Create((oriented.Width - side) / 2, (oriented.Height - side) / 2, side, side);
        }

        var scale = Math.Min(1d, Math.Min((double)options.MaxWidth / source.Width, (double)options.MaxHeight / source.Height));
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidImageException(l["The image could not be processed."]);
        surface.Canvas.Clear(SKColors.Transparent);
        using (var image = SKImage.FromBitmap(oriented))
        {
            // At 1:1 copy pixels exactly: a resampling filter would soften the text in screenshots.
            var sampling = width == source.Width && height == source.Height
                ? new SKSamplingOptions(SKFilterMode.Nearest)
                : new SKSamplingOptions(SKCubicResampler.Mitchell);
            surface.Canvas.DrawImage(image, source, SKRect.Create(width, height), sampling);
        }

        using var snapshot = surface.Snapshot();
        try
        {
            return SkiaEncoding.Encode(snapshot, options.Format, options.Quality, options.Lossless);
        }
        catch (InvalidImageException ex)
        {
            throw new InvalidImageException(l["The image could not be processed."], ex);
        }
    }

    internal static bool HasSupportedSignature(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) // PNG
        || bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) // JPEG
        || (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8));

    private async Task<byte[]> ReadLimitedAsync(Stream input, long maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw new InvalidImageException(l["The image is larger than {0} MB.", maxBytes / (1024 * 1024)]);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Applies the EXIF orientation so the stored image is upright without metadata.</summary>
    private static SKBitmap Orient(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft)
        {
            return bitmap.Copy();
        }

        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var result = new SKBitmap(new SKImageInfo(swap ? bitmap.Height : bitmap.Width, swap ? bitmap.Width : bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(result);
        float w = bitmap.Width, h = bitmap.Height;
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: canvas.Scale(-1, 1); canvas.Translate(-w, 0); break;
            case SKEncodedOrigin.BottomRight: canvas.RotateDegrees(180); canvas.Translate(-w, -h); break;
            case SKEncodedOrigin.BottomLeft: canvas.Scale(1, -1); canvas.Translate(0, -h); break;
            case SKEncodedOrigin.LeftTop: canvas.RotateDegrees(90); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.RightTop: canvas.Translate(h, 0); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightBottom: canvas.Translate(h, w); canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.LeftBottom: canvas.Translate(0, w); canvas.RotateDegrees(-90); break;
        }

        using (var image = SKImage.FromBitmap(bitmap))
        {
            canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        }

        return result;
    }
}
