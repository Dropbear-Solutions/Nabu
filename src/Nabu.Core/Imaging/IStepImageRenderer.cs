using Nabu.Core.Guides;

namespace Nabu.Core.Imaging;

/// <summary>Options for <see cref="IStepImageRenderer"/>.</summary>
public sealed record StepRenderOptions
{
    /// <summary>Scale the result down to at most this width (thumbnails); null keeps the size.</summary>
    public int? MaxWidth { get; init; }

    public bool Lossless { get; init; } = true;

    public int Quality { get; init; } = 80;
}

/// <summary>
/// PRV-02 and IMG-08: bakes a <see cref="StepView"/> into a copy of the original screenshot. Blur regions are
/// destroyed, not just softened: the original pixels in them cannot be recovered from the result.
/// </summary>
public interface IStepImageRenderer
{
    /// <summary>Bumped whenever the output for the same input changes, so cached renditions are rebuilt.</summary>
    int Version { get; }

    Task<ProcessedImage> RenderAsync(Stream original, StepView view, StepRenderOptions options, CancellationToken cancellationToken);
}
