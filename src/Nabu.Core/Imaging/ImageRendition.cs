namespace Nabu.Core.Imaging;

/// <summary>
/// GEN-07, NFR-04 and ADR 0028: the sizes a step image is rendered at. <see cref="Full"/> is the flattened image at
/// its own size, lossless (exports, "open full size"); the others are lossy WebP scaled down to at most that width,
/// for <c>srcset</c>. A size at or above the image's own width is never made: the full image stands in for it.
/// </summary>
public static class RenditionSizes
{
    public const int Full = 0;

    /// <summary>
    /// PRV-07 (ADR 0043): the image editors draw on: full size and lossless, with every blur and redaction baked in but
    /// no crop and no highlight, which the editor draws itself. Made on demand, never ahead of time.
    /// </summary>
    public const int Editor = -1;

    /// <summary>
    /// GEN-07 (ADR 0074): the editors' image scaled down to at most <paramref name="width"/> (one of
    /// <see cref="Widths"/>), for the <c>srcset</c> of the editor's step cards; stored as the negative width. The image
    /// editor itself, which draws over exact pixels, keeps <see cref="Editor"/> (ADR 0028).
    /// </summary>
    public static int EditorAt(int width) => Widths.Contains(width) ? -width : Editor;

    /// <summary>Whether <paramref name="size"/> is the editors' image (<see cref="Editor"/>) or a smaller one of it (<see cref="EditorAt"/>).</summary>
    public static bool IsEditor(int size) => size < 0;

    /// <summary>The library card and the smallest <c>srcset</c> candidate.</summary>
    public const int Thumbnail = 400;

    public static IReadOnlyList<int> Widths { get; } = [400, 800, 1280, 1920];

    /// <summary>Every size worth making for an image <paramref name="renderedWidth"/> pixels wide, smallest first, full last.</summary>
    public static IReadOnlyList<int> For(int renderedWidth) => [.. Widths.Where(w => w < renderedWidth), Full];

    /// <summary>
    /// The size actually stored for a request: a width the image does not exceed is served by the full image (for the
    /// editors' image, by <see cref="Editor"/>; <paramref name="renderedWidth"/> is then the image's own width).
    /// </summary>
    public static int Effective(int size, int renderedWidth) =>
        IsEditor(size)
            ? size == Editor || -size >= renderedWidth || !Widths.Contains(-size) ? Editor : size
            : size == Full || size >= renderedWidth || !Widths.Contains(size) ? Full : size;

    /// <summary>The nearest size not smaller than <paramref name="requested"/>, for a <c>?w=</c> query value.</summary>
    public static int Parse(int? requested) =>
        requested is not > 0 ? Full : Widths.FirstOrDefault(w => w >= requested.Value, Full);

    public static StepRenderOptions Options(int size) => size switch
    {
        Full or Editor => new StepRenderOptions { Lossless = true },
        Thumbnail => new StepRenderOptions { MaxWidth = size, Lossless = false, Quality = 80 },
        < 0 => new StepRenderOptions { MaxWidth = -size, Lossless = false, Quality = 90 },
        _ => new StepRenderOptions { MaxWidth = size, Lossless = false, Quality = 90 },
    };
}

/// <summary>
/// ADR 0028: a cached rendering of a step image (flattened: blur, crop and highlight baked in) at one size. Stored by
/// what it shows (<see cref="SourceHash"/>, the step's <c>ImageSourceHash</c>), not by step, so copies of a step share
/// it. A rendition is valid only while some step still has that source hash and the renderer has not changed;
/// otherwise it is never served, and the storage clean-up removes it.
/// </summary>
public sealed class ImageRendition
{
    public const string Folder = "renditions";

    public byte[] SourceHash { get; set; } = [];

    /// <summary>The renderer version that made it (<see cref="IStepImageRenderer.Version"/>).</summary>
    public int RendererVersion { get; set; }

    /// <summary>One of <see cref="RenditionSizes"/>.</summary>
    public int Size { get; set; }

    /// <summary><c>renditions/{random}.webp</c>: a new key per render, so a blob is only ever deleted with its own row.</summary>
    public string BlobKey { get; set; } = string.Empty;

    public int Width { get; set; }

    public int Height { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>When the clean-up first found no step showing it; cleared if one does again.</summary>
    public DateTime? OrphanedUtc { get; set; }
}
