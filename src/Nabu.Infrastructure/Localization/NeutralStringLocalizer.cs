using System.Globalization;
using Microsoft.Extensions.Localization;

namespace Nabu.Infrastructure.Localization;

/// <summary>
/// L10N-01 (ADR 0029): the English text itself, for hosts that register no resources. The web host replaces it with
/// the shared resource, whose keys are this same English text.
/// </summary>
internal sealed class NeutralStringLocalizer : IStringLocalizer
{
    public LocalizedString this[string name] => new(name, name, resourceNotFound: true);

    public LocalizedString this[string name, params object[] arguments] =>
        new(name, string.Format(CultureInfo.CurrentCulture, name, arguments), resourceNotFound: true);

    public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
}

/// <summary>
/// L10N-03: the templates of generated text (step text, guide titles) from the shared resource, in the current UI culture.
/// </summary>
internal sealed class LocalizedTextTemplates(IStringLocalizer localizer) : Core.Generation.ITextTemplates
{
    public Core.Generation.TextTemplate this[string english] => new(english, localizer[english].Value);
}

/// <summary>
/// L10N-06, L10N-03: runs code (rendering an email for its recipient, writing a guide for the person who recorded it) in
/// another culture, for its language and its date and number formats; the previous culture comes back when the scope is
/// disposed.
/// </summary>
public readonly struct CultureScope : IDisposable
{
    private readonly CultureInfo _culture;
    private readonly CultureInfo _uiCulture;

    private CultureScope(CultureInfo culture)
    {
        _culture = CultureInfo.CurrentCulture;
        _uiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    /// <summary>Switches to <paramref name="name"/> if it is a known culture; otherwise keeps the current one.</summary>
    public static CultureScope For(string? name)
    {
        CultureInfo culture;
        try
        {
            culture = string.IsNullOrWhiteSpace(name) ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(name, predefinedOnly: true);
        }
        catch (CultureNotFoundException)
        {
            culture = CultureInfo.CurrentCulture;
        }

        return new CultureScope(culture);
    }

    public void Dispose()
    {
        if (_culture is not null)
        {
            CultureInfo.CurrentCulture = _culture;
            CultureInfo.CurrentUICulture = _uiCulture;
        }
    }
}
