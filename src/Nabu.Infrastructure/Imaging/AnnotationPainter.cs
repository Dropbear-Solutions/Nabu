using System.Globalization;
using Nabu.Core.Guides;
using SkiaSharp;

namespace Nabu.Infrastructure.Imaging;

/// <summary>
/// IMG-04 to IMG-07 and A11Y-04 (ADR 0055): draws a step's annotations on its screenshot, with the numbers of
/// <see cref="AnnotationStyle"/>, which the editor draws with too. Spotlights first (they dim what is under the
/// rest), then the others in order, each on top of the one before. Text is set in Inter, which Nabu ships.
/// </summary>
internal static class AnnotationPainter
{
    private static readonly Lazy<SKTypeface> Bold = new(() => Load("Inter-Bold.ttf"));

    /// <summary>The typeface of labels and badges, for tests that measure text.</summary>
    internal static SKTypeface Typeface => Bold.Value;

    public static void Draw(SKCanvas canvas, IReadOnlyList<Annotation> annotations, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(annotations);
        if (annotations.Count == 0)
        {
            return;
        }

        var unit = (float)AnnotationStyle.Unit(width, height);
        DrawSpotlights(canvas, [.. annotations.Where(a => a.Kind == AnnotationKind.Spotlight)], width, height, unit);
        foreach (var annotation in annotations.Where(a => a.Kind != AnnotationKind.Spotlight))
        {
            var stroke = unit * (float)AnnotationStyle.StrokeScale[annotation.Size];
            switch (annotation.Kind)
            {
                case AnnotationKind.Rectangle when annotation.Box is { } box:
                    Stroke(canvas, annotation, stroke, (c, paint) => c.DrawRoundRect(Rect(box), stroke, stroke, paint));
                    break;
                case AnnotationKind.Ellipse when annotation.Box is { } box:
                    Stroke(canvas, annotation, stroke, (c, paint) => c.DrawOval(Rect(box), paint));
                    break;
                case AnnotationKind.Line when annotation.Points is [var from, var to, ..]:
                    Stroke(canvas, annotation, stroke, (c, paint) => c.DrawLine(from.X, from.Y, to.X, to.Y, paint));
                    break;
                case AnnotationKind.Freehand when annotation.Points is { Count: >= 2 } points:
                    using (var path = Polyline(points))
                    {
                        Stroke(canvas, annotation, stroke, (c, paint) => c.DrawPath(path, paint));
                    }

                    break;
                case AnnotationKind.Arrow when annotation.Points is [var tail, var tip, ..]:
                    DrawArrow(canvas, annotation, tail, tip, stroke);
                    break;
                case AnnotationKind.Text when annotation is { Box: { } anchor, Text: { } text }:
                    DrawLabel(canvas, annotation, anchor, text, unit, width);
                    break;
                case AnnotationKind.Badge when annotation is { Points: [var centre, ..], Number: { } number }:
                    DrawBadge(canvas, annotation, centre, number, unit);
                    break;
            }
        }
    }

    /// <summary>IMG-06: everything outside the spotlights darkened, and each one outlined thinly in its colour.</summary>
    private static void DrawSpotlights(SKCanvas canvas, List<Annotation> spotlights, int width, int height, float unit)
    {
        if (spotlights.Count == 0)
        {
            return;
        }

        canvas.Save();
        foreach (var spotlight in spotlights)
        {
            canvas.ClipRect(Rect(spotlight.Box!), SKClipOperation.Difference, antialias: true);
        }

        using (var dim = new SKPaint { Color = new SKColor(0, 0, 0, (byte)Math.Round(255 * AnnotationStyle.SpotlightDim)), IsAntialias = true })
        {
            canvas.DrawRect(SKRect.Create(width, height), dim);
        }

        canvas.Restore();
        foreach (var spotlight in spotlights)
        {
            var stroke = unit * (float)AnnotationStyle.StrokeScale[AnnotationSize.Small];
            Stroke(canvas, spotlight, stroke, (c, paint) => c.DrawRect(Rect(spotlight.Box!), paint));
        }
    }

    /// <summary>A line ending in a filled arrowhead; the head shrinks to fit a short arrow.</summary>
    private static void DrawArrow(SKCanvas canvas, Annotation arrow, ImagePoint tail, ImagePoint tip, float stroke)
    {
        var dx = tip.X - tail.X;
        var dy = tip.Y - tail.Y;
        var length = MathF.Sqrt((dx * dx) + (dy * dy));
        if (length < 1)
        {
            return;
        }

        var head = Math.Min(stroke * (float)AnnotationStyle.ArrowHeadLength, length * 0.6f);
        var half = head * (float)(AnnotationStyle.ArrowHeadHalfWidth / AnnotationStyle.ArrowHeadLength);
        var (ux, uy) = (dx / length, dy / length);
        var baseX = tip.X - (ux * head);
        var baseY = tip.Y - (uy * head);
        using var builder = new SKPathBuilder();
        builder.MoveTo(tip.X, tip.Y);
        builder.LineTo(baseX - (uy * half), baseY + (ux * half));
        builder.LineTo(baseX + (uy * half), baseY - (ux * half));
        builder.Close();
        using var headPath = builder.Detach();

        // The shaft stops inside the head, so its round end never shows past the point.
        var shaftEndX = baseX + (ux * Math.Min(head * 0.5f, stroke));
        var shaftEndY = baseY + (uy * Math.Min(head * 0.5f, stroke));
        if (arrow.HighContrast)
        {
            using var halo = HaloPaint(arrow, stroke);
            canvas.DrawLine(tail.X, tail.Y, shaftEndX, shaftEndY, halo);
            halo.StrokeJoin = SKStrokeJoin.Round;
            canvas.DrawPath(headPath, halo);
        }

        using var paint = StrokePaint(arrow.Color, stroke);
        canvas.DrawLine(tail.X, tail.Y, shaftEndX, shaftEndY, paint);
        paint.Style = SKPaintStyle.StrokeAndFill;
        paint.StrokeWidth = Math.Max(1, stroke / 3);
        paint.StrokeJoin = SKStrokeJoin.Round;
        canvas.DrawPath(headPath, paint);
    }

    /// <summary>IMG-05: the text on a rounded label of its colour, kept inside the image's width.</summary>
    private static void DrawLabel(SKCanvas canvas, Annotation label, ImageRect anchor, string text, float unit, int imageWidth)
    {
        using var font = new SKFont(Bold.Value, unit * (float)AnnotationStyle.FontScale[label.Size]) { Subpixel = true };
        var lines = text.Split('\n');
        var padding = unit * (float)AnnotationStyle.LabelPadding;
        var lineHeight = font.Size * (float)AnnotationStyle.LineHeight;
        using var textPaint = new SKPaint { Color = SKColor.Parse(AnnotationStyle.TextOn(label.Color)), IsAntialias = true };
        var textWidth = lines.Max(line => font.MeasureText(line, textPaint));
        var width = textWidth + (2 * padding);
        var height = (lines.Length * lineHeight) + (2 * padding);
        var left = Math.Max(0, Math.Min(anchor.X, imageWidth - width));
        var box = SKRect.Create(left, anchor.Y, width, height);
        var radius = unit * (float)AnnotationStyle.LabelRadius;
        if (label.HighContrast)
        {
            using var halo = HaloPaint(label, unit);
            canvas.DrawRoundRect(box, radius, radius, halo);
        }

        using (var fill = new SKPaint { Color = SKColor.Parse(label.Color), IsAntialias = true })
        {
            canvas.DrawRoundRect(box, radius, radius, fill);
        }

        // Each line sits on a baseline that centres the font's ascent and descent in its line height.
        var ascent = -font.Metrics.Ascent;
        var descent = font.Metrics.Descent;
        for (var i = 0; i < lines.Length; i++)
        {
            var baseline = box.Top + padding + (i * lineHeight) + ((lineHeight - (ascent + descent)) / 2) + ascent;
            canvas.DrawText(lines[i], box.Left + padding, baseline, SKTextAlign.Left, font, textPaint);
        }
    }

    /// <summary>IMG-05: a numbered circle, the number centred in it.</summary>
    private static void DrawBadge(SKCanvas canvas, Annotation badge, ImagePoint centre, int number, float unit)
    {
        var radius = unit * (float)AnnotationStyle.BadgeScale[badge.Size] / 2;
        if (badge.HighContrast)
        {
            using var halo = new SKPaint { Color = SKColor.Parse(AnnotationStyle.HaloOf(badge.Color)), IsAntialias = true };
            canvas.DrawCircle(centre.X, centre.Y, radius + (unit * (float)AnnotationStyle.HaloWidth), halo);
        }

        using (var fill = new SKPaint { Color = SKColor.Parse(badge.Color), IsAntialias = true })
        {
            canvas.DrawCircle(centre.X, centre.Y, radius, fill);
        }

        var label = number.ToString(CultureInfo.InvariantCulture);
        using var font = new SKFont(Bold.Value, radius * (label.Length > 2 ? 0.8f : 1.1f)) { Subpixel = true };
        using var textPaint = new SKPaint { Color = SKColor.Parse(AnnotationStyle.TextOn(badge.Color)), IsAntialias = true };
        var baseline = centre.Y + ((-font.Metrics.Ascent - font.Metrics.Descent) / 2);
        canvas.DrawText(label, centre.X, baseline, SKTextAlign.Center, font, textPaint);
    }

    /// <summary>A stroked shape, with its A11Y-04 outline under it when it is high contrast.</summary>
    private static void Stroke(SKCanvas canvas, Annotation annotation, float stroke, Action<SKCanvas, SKPaint> draw)
    {
        if (annotation.HighContrast)
        {
            using var halo = HaloPaint(annotation, stroke);
            draw(canvas, halo);
        }

        using var paint = StrokePaint(annotation.Color, stroke);
        draw(canvas, paint);
    }

    private static SKPaint StrokePaint(string color, float stroke) => new()
    {
        Color = SKColor.Parse(color),
        IsAntialias = true,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = stroke,
        StrokeCap = SKStrokeCap.Round,
        StrokeJoin = SKStrokeJoin.Round,
    };

    /// <summary>A11Y-04: the contrasting outline, a stroke wider by <see cref="AnnotationStyle.HaloWidth"/> on each side.</summary>
    private static SKPaint HaloPaint(Annotation annotation, float stroke)
    {
        var paint = StrokePaint(AnnotationStyle.HaloOf(annotation.Color), stroke * (1 + (2 * (float)AnnotationStyle.HaloWidth)));
        return paint;
    }

    private static SKPath Polyline(IReadOnlyList<ImagePoint> points)
    {
        using var builder = new SKPathBuilder();
        builder.MoveTo(points[0].X, points[0].Y);
        for (var i = 1; i < points.Count; i++)
        {
            builder.LineTo(points[i].X, points[i].Y);
        }

        return builder.Detach();
    }

    private static SKRect Rect(ImageRect box) => SKRect.Create(box.X, box.Y, box.Width, box.Height);

    private static SKTypeface Load(string file)
    {
        var name = "Nabu.Fonts." + file;
        using var stream = typeof(AnnotationPainter).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The font {name} is missing from the build.");

        // Copied into native memory, which the typeface keeps for the life of the process.
        var data = SKData.Create(stream);
        return SKTypeface.FromData(data) ?? throw new InvalidOperationException($"The font {name} cannot be read.");
    }
}
