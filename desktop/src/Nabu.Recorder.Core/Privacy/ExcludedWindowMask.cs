using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Recording;

namespace Nabu.Recorder.Core.Privacy;

/// <summary>
/// DSK-07 (ADR 0085): which parts of a screenshot of the screen show a window of an excluded app, to black out before
/// the image is kept. A step is never taken in an excluded app, but a monitor or region screenshot of another app can
/// show a password manager open beside it. Each excluded window is blacked out where it shows: its frame, less the
/// parts that opaque windows in front of it cover. A window that lets what is behind it show through (layered,
/// click-through, or left out of captures) covers nothing.
/// </summary>
public static class ExcludedWindowMask
{
    /// <summary>Past this many pieces, an excluded window is blacked out whole rather than followed around what covers it.</summary>
    public const int MaxPieces = 256;

    /// <param name="area">What the screenshot shows.</param>
    /// <param name="windows">The visible top-level windows over it, front to back.</param>
    /// <returns>Rectangles relative to the screenshot.</returns>
    public static IReadOnlyList<PixelRect> Regions(CaptureArea area, IReadOnlyList<ScreenWindow> windows, ExcludedApps excluded)
    {
        ArgumentNullException.ThrowIfNull(area);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(excluded);
        var covers = new List<PixelRect>();
        var regions = new List<PixelRect>();
        foreach (var window in windows)
        {
            var shown = window.Frame.Intersect(area.Bounds);
            if (shown.IsEmpty)
            {
                continue;
            }

            if (excluded.IsExcluded(window.ProcessName))
            {
                regions.AddRange(Uncovered(shown, covers).Select(part => part.Offset(-area.Bounds.X, -area.Bounds.Y)));
            }

            if (window.Opaque)
            {
                covers.Add(shown);
            }
        }

        return regions;
    }

    /// <summary>The parts of <paramref name="rect"/> that none of <paramref name="covers"/> covers.</summary>
    internal static IReadOnlyList<PixelRect> Uncovered(PixelRect rect, IReadOnlyList<PixelRect> covers)
    {
        List<PixelRect> pieces = [rect];
        foreach (var cover in covers)
        {
            pieces = [.. pieces.SelectMany(piece => Subtract(piece, cover))];
            if (pieces.Count == 0)
            {
                break;
            }

            if (pieces.Count > MaxPieces)
            {
                return [rect];
            }
        }

        return pieces;
    }

    /// <summary><paramref name="rect"/> less <paramref name="cover"/>: up to four rectangles, above, below, left and right of it.</summary>
    internal static IEnumerable<PixelRect> Subtract(PixelRect rect, PixelRect cover)
    {
        var overlap = rect.Intersect(cover);
        if (overlap.IsEmpty)
        {
            return [rect];
        }

        return new[]
        {
            PixelRect.FromEdges(rect.X, rect.Y, rect.Right, overlap.Y),
            PixelRect.FromEdges(rect.X, overlap.Bottom, rect.Right, rect.Bottom),
            PixelRect.FromEdges(rect.X, overlap.Y, overlap.X, overlap.Bottom),
            PixelRect.FromEdges(overlap.Right, overlap.Y, rect.Right, overlap.Bottom),
        }.Where(piece => !piece.IsEmpty);
    }
}
