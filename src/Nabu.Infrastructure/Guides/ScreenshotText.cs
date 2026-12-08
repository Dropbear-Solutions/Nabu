using Microsoft.Extensions.Localization;

namespace Nabu.Infrastructure.Guides;

/// <summary>
/// A11Y-03: a screenshot's alternative text, written from its step's text so that someone who cannot see the image
/// knows what it shows: "Screenshot of step 3: Click the Save button". The viewer, share links, embeds, pages and every
/// export use it; a step without text keeps "Screenshot of step 3".
/// </summary>
public static class ScreenshotText
{
    /// <summary>The most characters of step text the alternative text carries; a screen reader reads it in one go.</summary>
    public const int MaxStepTextLength = 150;

    public static string Alt(IStringLocalizer l, int number, string? stepText)
    {
        ArgumentNullException.ThrowIfNull(l);
        return Tidy(stepText) is { } text ? l["Screenshot of step {0}: {1}", number, text] : l["Screenshot of step {0}", number];
    }

    /// <summary>Whitespace collapsed (step text keeps its line breaks), cut at <see cref="MaxStepTextLength"/>.</summary>
    private static string? Tidy(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= MaxStepTextLength ? collapsed : collapsed[..(MaxStepTextLength - 1)].TrimEnd() + "…";
    }
}
