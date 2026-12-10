using System.Globalization;

namespace Nabu.Recorder.Core.Properties;

/// <summary>
/// L10N-01 (ADR 0085): fills in a text of <see cref="Strings"/> that has placeholders, in the culture the person uses.
/// The texts change with the language, so there is no format to cache (CA1863 is for fixed formats).
/// </summary>
public static class Texts
{
    public static string Format(string text, params object?[] values) => string.Format(CultureInfo.CurrentCulture, text, values);
}
