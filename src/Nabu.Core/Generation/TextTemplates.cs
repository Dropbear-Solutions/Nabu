using System.Globalization;

namespace Nabu.Core.Generation;

/// <summary>
/// L10N-03 (ADR 0029): the words of generated text. A template is the English text with numbered placeholders, which is
/// also its key in the shared resource; it comes back in the current UI culture, which guide generation sets to the
/// language of the person who recorded. Callers write <c>l["Click {0}"]</c> with a literal, so the resource file lists
/// every template.
/// </summary>
public interface ITextTemplates
{
    /// <summary><paramref name="english"/> in the current UI culture, or as it is when there is no translation.</summary>
    TextTemplate this[string english] { get; }
}

/// <summary>A template in English and in the language the text is written in.</summary>
public readonly record struct TextTemplate(string English, string Translated)
{
    /// <summary>
    /// The template with its placeholders filled in, in the current culture. A translation whose placeholders are broken
    /// gives the English text instead: a bad translation must never stop a guide being written.
    /// </summary>
    public string Format(params object?[] values)
    {
        try
        {
            return string.Format(CultureInfo.CurrentCulture, Translated, values);
        }
        catch (FormatException)
        {
            return string.Format(CultureInfo.CurrentCulture, English, values);
        }
    }
}

/// <summary>The English templates as they are: for hosts without resources, and for tests.</summary>
public sealed class EnglishTextTemplates : ITextTemplates
{
    public static EnglishTextTemplates Instance { get; } = new();

    public TextTemplate this[string english] => new(english, english);
}
