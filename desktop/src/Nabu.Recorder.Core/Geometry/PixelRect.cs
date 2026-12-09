using System.Globalization;

namespace Nabu.Recorder.Core.Geometry;

/// <summary>A point in physical pixels (DSK-04): on the virtual screen, or relative to a screenshot.</summary>
public readonly record struct PixelPoint(int X, int Y)
{
    public PixelPoint Offset(int dx, int dy) => new(X + dx, Y + dy);
}

/// <summary>A size in physical pixels.</summary>
public readonly record struct PixelSize(int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>
/// DSK-04: a rectangle in physical pixels, on the virtual screen (whose origin is the primary monitor's top left, so
/// monitors to its left or above have negative coordinates) or relative to a screenshot.
/// </summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public PixelSize Size => new(Width, Height);

    public PixelPoint Center => new(X + (Width / 2), Y + (Height / 2));

    public long Area => IsEmpty ? 0 : (long)Width * Height;

    public static PixelRect FromEdges(int left, int top, int right, int bottom) => new(left, top, right - left, bottom - top);

    /// <summary>The one pixel at <paramref name="point"/>.</summary>
    public static PixelRect At(PixelPoint point) => new(point.X, point.Y, 1, 1);

    /// <summary>
    /// Reads <c>X,Y,Width,Height</c>, as <see cref="Format"/> writes it (DSK-03: the region chosen last time, in the
    /// person's settings). False for anything else, and for a rectangle with no area.
    /// </summary>
    public static bool TryParse(string? text, out PixelRect rect)
    {
        rect = default;
        var parts = text?.Split(',', StringSplitOptions.TrimEntries);
        if (parts is not { Length: 4 })
        {
            return false;
        }

        var values = new int[4];
        for (var i = 0; i < values.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out values[i]))
            {
                return false;
            }
        }

        rect = new PixelRect(values[0], values[1], values[2], values[3]);
        return !rect.IsEmpty;
    }

    /// <summary><c>X,Y,Width,Height</c>, in any culture.</summary>
    public string Format() => string.Create(CultureInfo.InvariantCulture, $"{X},{Y},{Width},{Height}");

    public bool Contains(PixelPoint point) => point.X >= X && point.X < Right && point.Y >= Y && point.Y < Bottom;

    public bool Contains(PixelRect other) => !other.IsEmpty && other.X >= X && other.Y >= Y && other.Right <= Right && other.Bottom <= Bottom;

    public bool IntersectsWith(PixelRect other) => !Intersect(other).IsEmpty;

    /// <summary>The part of this rectangle inside <paramref name="other"/>; empty when they do not overlap.</summary>
    public PixelRect Intersect(PixelRect other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top ? FromEdges(left, top, right, bottom) : default;
    }

    /// <summary>The smallest rectangle that holds both.</summary>
    public PixelRect Union(PixelRect other)
    {
        if (IsEmpty)
        {
            return other;
        }

        return other.IsEmpty
            ? this
            : FromEdges(Math.Min(X, other.X), Math.Min(Y, other.Y), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));
    }

    public PixelRect Offset(int dx, int dy) => this with { X = X + dx, Y = Y + dy };

    /// <summary>Grows the rectangle by <paramref name="margin"/> on every side.</summary>
    public PixelRect Inflate(int margin) => new(X - margin, Y - margin, Width + (2 * margin), Height + (2 * margin));
}
