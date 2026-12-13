using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Privacy;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Privacy;
using SkiaSharp;

namespace Nabu.Infrastructure.Ai;

/// <summary>
/// AI-08 (ADR 0062): text that may be sent to an AI provider. It can only be made by masking: every email address,
/// phone number, card number, IBAN, key and custom-rule match the workspace's detectors (or, with auto-redaction off,
/// Nabu's default detectors) find is replaced before the text can reach <see cref="AiGateway"/>.
/// </summary>
public sealed class AiText
{
    private AiText(string value) => Value = value;

    public string Value { get; }

    public override string ToString() => Value;

    internal static AiText Mask(string? text, DetectionOptions options) => new(SensitiveText.MaskText(text ?? string.Empty, options));
}

/// <summary>
/// AI-08 (ADR 0062): a picture that may be sent to an AI provider. It can only be made by <see cref="AiInputs"/>, from
/// the editor's rendition of a screenshot, where every blur and every detected region is already burnt into the
/// pixels (PRV-07): never from an original.
/// </summary>
public sealed class AiImage
{
    private AiImage(byte[] data, int width, int height)
    {
        Data = data;
        Width = width;
        Height = height;
    }

    /// <summary>A JPEG file.</summary>
    public ReadOnlyMemory<byte> Data { get; }

    public const string MediaType = "image/jpeg";

    public int Width { get; }

    public int Height { get; }

    internal static AiImage FromBitmap(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        return new AiImage(encoded.ToArray(), bitmap.Width, bitmap.Height);
    }
}

/// <summary>AI-08: masks text for one workspace, with its detectors.</summary>
public sealed class AiMasker(DetectionOptions options)
{
    public DetectionOptions Options { get; } = options;

    public AiText Text(string? text) => AiText.Mask(text, Options);
}

/// <summary>
/// AI-08 (ADR 0062): the only way text and pictures from a workspace become AI input. Text is masked with the
/// workspace's detectors; a picture is cut from the flattened editor rendition, never from an original.
/// </summary>
public sealed class AiInputs(RedactionService redaction, GuideMediaService media, IBlobStore blobs)
{
    /// <summary>The longest side of a picture sent to a vision model.</summary>
    public const int MaxImageSide = 1024;

    /// <summary>The masker for <paramref name="workspaceId"/>: its detectors and rules, or Nabu's defaults when auto-redaction is off.</summary>
    public async Task<AiMasker> MaskerAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var settings = await redaction.ForWorkspaceAsync(workspaceId, cancellationToken);
        return new AiMasker(settings.Detection ?? DetectionOptions.Default);
    }

    /// <summary>
    /// AI-04: the part of a step's screenshot around what was clicked (its highlight), from the flattened editor
    /// rendition; the whole screenshot when it has no highlight. Null without a screenshot.
    /// </summary>
    public async Task<AiImage?> AroundTargetAsync(Step step, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step is not { ImageWidth: > 0 and var originalWidth })
        {
            return null;
        }

        var rendition = await media.EnsureRenditionAsync(step, RenditionSizes.Editor, cancellationToken);
        if (rendition is null)
        {
            return null;
        }

        await using var stream = await blobs.OpenReadAsync(rendition.BlobKey, cancellationToken);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        using var picture = SKBitmap.Decode(buffer.ToArray());
        if (picture is null)
        {
            return null;
        }

        var scale = picture.Width / (double)originalWidth;
        var area = Around(StepView.Parse(step.ViewJson).Highlight, scale, picture.Width, picture.Height);
        using var cropped = new SKBitmap(area.Width, area.Height);
        if (!picture.ExtractSubset(cropped, area))
        {
            return null;
        }

        var shrink = Math.Min(1, MaxImageSide / (double)Math.Max(area.Width, area.Height));
        if (shrink >= 1)
        {
            return AiImage.FromBitmap(cropped);
        }

        var size = new SKImageInfo(Math.Max(1, (int)(area.Width * shrink)), Math.Max(1, (int)(area.Height * shrink)));
        using var small = cropped.Resize(size, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return small is null ? null : AiImage.FromBitmap(small);
    }

    /// <summary>
    /// The area to send: the highlight with room around it (at least 200 pixels, or as much again as the highlight
    /// on each side), inside the picture; the whole picture without a highlight.
    /// </summary>
    public static SKRectI Around(ImageRect? highlight, double scale, int width, int height)
    {
        if (highlight is null || highlight.Width <= 0 || highlight.Height <= 0)
        {
            return new SKRectI(0, 0, width, height);
        }

        var x = highlight.X * scale;
        var y = highlight.Y * scale;
        var w = highlight.Width * scale;
        var h = highlight.Height * scale;
        var marginX = Math.Max(200, w);
        var marginY = Math.Max(200, h);
        var left = (int)Math.Clamp(Math.Floor(x - marginX), 0, width - 1);
        var top = (int)Math.Clamp(Math.Floor(y - marginY), 0, height - 1);
        var right = (int)Math.Clamp(Math.Ceiling(x + w + marginX), left + 1, width);
        var bottom = (int)Math.Clamp(Math.Ceiling(y + h + marginY), top + 1, height);
        return new SKRectI(left, top, right, bottom);
    }
}
