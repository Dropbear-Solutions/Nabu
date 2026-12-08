using Nabu.Core.Guides;

namespace Nabu.Core.Privacy;

/// <summary>PRV-10: a word OCR read in a screenshot, with its box in the image's pixels.</summary>
public sealed record OcrWord(string Text, ImageRect Box, double Confidence);

/// <summary>PRV-10: a line of words, in reading order.</summary>
public sealed record OcrLine(IReadOnlyList<OcrWord> Words);

/// <summary>PRV-03 (ADR 0042): a region of a screenshot to blur, and why.</summary>
public sealed record DetectedRegion(ImageRect Box, RedactionKind Kind, string? Detail);

/// <summary>
/// PRV-03 (ADR 0042): runs the detectors over the lines OCR read in a screenshot and returns the boxes to blur. A line's
/// words are joined with single spaces, so a phone number or an IBAN split into several words is still found; a match
/// covers every word it touches, whole, with a margin, so no part of the value stays readable.
/// </summary>
public static class OcrLayout
{
    /// <summary>The margin around each box, in pixels: OCR boxes hug the glyphs, and descenders or anti-aliasing would show.</summary>
    public const int Margin = 4;

    public static IReadOnlyList<DetectedRegion> Detect(IEnumerable<OcrLine> lines, DetectionOptions options, int imageWidth, int imageHeight)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var regions = new List<DetectedRegion>();
        foreach (var line in lines)
        {
            var text = new System.Text.StringBuilder();
            var spans = new List<(int Start, int End, OcrWord Word)>();
            foreach (var word in line.Words.Where(w => w.Text.Length > 0))
            {
                if (text.Length > 0)
                {
                    text.Append(' ');
                }

                spans.Add((text.Length, text.Length + word.Text.Length, word));
                text.Append(word.Text);
            }

            foreach (var match in SensitiveText.Find(text.ToString(), options))
            {
                var words = spans.Where(s => s.Start < match.End && match.Start < s.End).Select(s => s.Word.Box).ToList();
                if (words.Count == 0)
                {
                    continue;
                }

                var left = words.Min(b => b.X) - Margin;
                var top = words.Min(b => b.Y) - Margin;
                var right = words.Max(b => b.Right) + Margin;
                var bottom = words.Max(b => b.Bottom) + Margin;
                if (new ImageRect(left, top, right - left, bottom - top).ClampTo(imageWidth, imageHeight) is { } box)
                {
                    regions.Add(new DetectedRegion(box, match.Kind, match.Detail));
                }
            }
        }

        return regions;
    }
}
