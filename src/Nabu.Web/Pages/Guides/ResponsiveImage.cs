using System.Globalization;
using Nabu.Core.Imaging;

namespace Nabu.Web.Pages.Guides;

/// <summary>
/// GEN-07 and NFR-04 (ADR 0028): the <c>srcset</c> and <c>sizes</c> of an image shown in a reading column, so the
/// browser picks the smallest rendition that is sharp on its screen. Steps of guides and (ADR 0074) images of pages
/// use the same.
/// </summary>
public static class ResponsiveImage
{
    /// <summary>The widest a reading column shows an image: <c>.guide-viewer</c> and <c>.page-content</c> are at most 60rem.</summary>
    public const int ColumnWidth = 960;

    /// <summary>
    /// One candidate for each of <see cref="RenditionSizes.For"/>, made by <paramref name="url"/>; the full image is
    /// described by its own width.
    /// </summary>
    public static string SrcSet(int renderedWidth, Func<int, string> url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return string.Join(", ", RenditionSizes.For(renderedWidth).Select(size =>
            string.Create(CultureInfo.InvariantCulture, $"{url(size)} {(size == RenditionSizes.Full ? renderedWidth : size)}w")));
    }

    /// <summary>
    /// The width the image takes: the column, or its own width if narrower (<paramref name="fillsColumn"/>: an image
    /// that is always as wide as the column, as a crop is). Plain media conditions only, so every browser understands them.
    /// </summary>
    public static string Sizes(int renderedWidth, bool fillsColumn = false) =>
        fillsColumn || renderedWidth >= ColumnWidth
            ? "(min-width: 62rem) 60rem, 100vw"
            : string.Create(CultureInfo.InvariantCulture, $"(min-width: {renderedWidth + 32}px) {renderedWidth}px, 100vw");
}
