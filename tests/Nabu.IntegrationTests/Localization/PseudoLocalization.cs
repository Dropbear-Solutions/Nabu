using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Localization;

/// <summary>
/// L10N-01 (ADR 0029): a test-only pseudo-language, <c>qps-ploc</c>. Every string from the resources comes back accented
/// and wrapped in ⟦ ⟧, so a page shown in it reveals any text that did not go through the localiser. The request asks
/// for it with the <see cref="Header"/> header; dates and numbers keep the person's culture.
/// </summary>
public static partial class PseudoLocalization
{
    public const string Culture = "qps-ploc";
    public const string Header = "X-Nabu-Test-UI-Culture";
    public const char Open = '⟦';
    public const char Close = '⟧';

    /// <summary>
    /// Makes <paramref name="factory"/>'s server able to show every page in the pseudo-language. With
    /// <paramref name="standingInFor"/> (a culture such as <c>fi-FI</c>), the pseudo-language also stands in for a
    /// translation into that culture's language, for text written where no request asks for a language: a guide
    /// generated for the person who recorded it (L10N-03).
    /// </summary>
    public static NabuAppFactory WithPseudoLocale(this NabuAppFactory factory, string? standingInFor = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        factory.ServiceOverrides.Add(services =>
        {
            services.AddSingleton<ResourceManagerStringLocalizerFactory>();
            services.Replace(ServiceDescriptor.Singleton<IStringLocalizerFactory>(provider =>
                new PseudoStringLocalizerFactory(provider.GetRequiredService<ResourceManagerStringLocalizerFactory>(), standingInFor)));
            services.PostConfigure<RequestLocalizationOptions>(options =>
            {
                options.SupportedUICultures = [.. options.SupportedUICultures ?? [], CultureInfo.GetCultureInfo(Culture)];
                options.RequestCultureProviders.Insert(0, new CustomRequestCultureProvider(context =>
                    Task.FromResult(string.Equals(context.Request.Headers[Header].ToString(), Culture, StringComparison.OrdinalIgnoreCase)
                        ? new ProviderCultureResult("en-GB", Culture)
                        : null)));
            });
        });
        return factory;
    }

    /// <summary>Makes every request of <paramref name="browser"/> ask for the pseudo-language.</summary>
    public static TestBrowser InPseudoLocale(this TestBrowser browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        browser.Client.DefaultRequestHeaders.Add(Header, Culture);
        return browser;
    }

    /// <summary>Accents the letters of <paramref name="text"/> and wraps it in ⟦ ⟧; {0}-style placeholders are kept.</summary>
    /// <remarks>
    /// Markup in a resource (text shown with <c>L.Html</c>, such as <c>If &lt;strong&gt;{0}&lt;/strong&gt; has an
    /// account</c>) is kept as it is, and each run of text around it is wrapped on its own: the page then parses as it
    /// would in a real language, and every text node shows whether it came from the resources.
    /// </remarks>
    public static string Pseudo(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tags = Tag().Matches(text);
        if (tags.Count == 0)
        {
            return Wrap(text);
        }

        var result = new StringBuilder(text.Length + (2 * tags.Count) + 2);
        var start = 0;
        foreach (Match tag in tags)
        {
            if (tag.Index > start)
            {
                result.Append(Wrap(text[start..tag.Index]));
            }

            result.Append(tag.Value);
            start = tag.Index + tag.Length;
        }

        return start < text.Length ? result.Append(Wrap(text[start..])).ToString() : result.ToString();
    }

    private static string Wrap(string text)
    {
        var result = new StringBuilder(text.Length + 2).Append(Open);
        var placeholder = false;
        var tag = false;
        foreach (var c in text)
        {
            // {0}-style placeholders and the markup of L.Html texts stay as they are.
            placeholder = c == '{' || (placeholder && c != '}');
            tag = c == '<' || (tag && c != '>');
            result.Append(placeholder || tag ? c : Accent(c));
        }

        return result.Append(Close).ToString();
    }

    /// <summary>The text left once everything inside ⟦ ⟧ (nested too: a translated name inside a message) is removed.</summary>
    public static string Untranslated(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (var previous = string.Empty; previous != text;)
        {
            previous = text;
            text = Wrapped().Replace(text, " ");
        }

        return text;
    }

    private static char Accent(char c) => c switch
    {
        'a' => 'å', 'e' => 'é', 'i' => 'ï', 'o' => 'ö', 'u' => 'ü', 'y' => 'ÿ', 'c' => 'ç', 'n' => 'ñ',
        'A' => 'Å', 'E' => 'É', 'I' => 'Ï', 'O' => 'Ö', 'U' => 'Ü', 'Y' => 'Ÿ', 'C' => 'Ç', 'N' => 'Ñ',
        _ => c,
    };

    [GeneratedRegex("⟦[^⟦⟧]*⟧")]
    private static partial Regex Wrapped();

    /// <summary>A start or end tag of the inline elements resources may carry, such as &lt;strong&gt;, &lt;/a&gt; or &lt;a href="{0}"&gt;.</summary>
    [GeneratedRegex(@"</?(?:a|abbr|b|br|code|em|i|kbd|small|span|strong)\b[^<>]*>")]
    private static partial Regex Tag();

    private sealed class PseudoStringLocalizerFactory(IStringLocalizerFactory inner, string? standingInFor) : IStringLocalizerFactory
    {
        public IStringLocalizer Create(Type resourceSource) => new PseudoStringLocalizer(inner.Create(resourceSource), standingInFor);

        public IStringLocalizer Create(string baseName, string location) => new PseudoStringLocalizer(inner.Create(baseName, location), standingInFor);
    }

    private sealed class PseudoStringLocalizer(IStringLocalizer inner, string? standingInFor) : IStringLocalizer
    {
        private bool Active
        {
            get
            {
                var name = CultureInfo.CurrentUICulture.Name;
                return string.Equals(name, Culture, StringComparison.OrdinalIgnoreCase) || string.Equals(name, standingInFor, StringComparison.OrdinalIgnoreCase);
            }
        }

        public LocalizedString this[string name] => Active ? Convert(inner[name]) : inner[name];

        public LocalizedString this[string name, params object[] arguments]
        {
            get
            {
                if (!Active)
                {
                    return inner[name, arguments];
                }

                var format = Convert(inner[name]);
                return new LocalizedString(name, string.Format(CultureInfo.CurrentCulture, format.Value, arguments), format.ResourceNotFound);
            }
        }

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) =>
            Active ? inner.GetAllStrings(includeParentCultures).Select(Convert) : inner.GetAllStrings(includeParentCultures);

        private static LocalizedString Convert(LocalizedString s) => new(s.Name, Pseudo(s.Value), s.ResourceNotFound, s.SearchedLocation);
    }
}
