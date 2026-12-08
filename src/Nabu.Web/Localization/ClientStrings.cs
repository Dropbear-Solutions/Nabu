using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-01 (ADR 0029): the text scripts show, as one small script per language that sets <c>window.nabu.strings</c>.
/// <c>nabu.t('English text')</c> (site.js) looks a string up there and falls back to the English key. The address
/// carries a hash of the content, so browsers cache it for good and fetch it again only when a translation changes.
/// </summary>
public sealed class ClientStrings(IStringLocalizerFactory factory, IOptions<RequestLocalizationOptions> localization)
{
    public const string RoutePrefix = "/i18n/";

    /// <summary>The default encoder escapes &lt;, &gt; and &amp;, so no translation can close the script element it is loaded into.</summary>
    private static readonly JsonSerializerOptions Json = new();

    private readonly ConcurrentDictionary<string, Bundle> _bundles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The address of the script for <paramref name="uiCulture"/>.</summary>
    public string UrlFor(CultureInfo uiCulture)
    {
        ArgumentNullException.ThrowIfNull(uiCulture);
        var bundle = Get(uiCulture.Name) ?? Get(UiCultures.Neutral)!;
        return string.Create(CultureInfo.InvariantCulture, $"{RoutePrefix}{bundle.Culture}.js?v={bundle.Version}");
    }

    /// <summary>The script for a supported UI culture, or null for any other name.</summary>
    public Bundle? Get(string culture)
    {
        var supported = localization.Value.SupportedUICultures?.FirstOrDefault(c => string.Equals(c.Name, culture, StringComparison.OrdinalIgnoreCase))
            ?? (string.Equals(culture, UiCultures.Neutral, StringComparison.OrdinalIgnoreCase) ? CultureInfo.GetCultureInfo(UiCultures.Neutral) : null);
        return supported is null ? null : _bundles.GetOrAdd(supported.Name, _ => Build(supported));
    }

    private Bundle Build(CultureInfo culture)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = culture;
            var strings = factory.Create(typeof(ClientResource))
                .GetAllStrings(includeParentCultures: true)
                .GroupBy(s => s.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);

            var json = JsonSerializer.Serialize(new SortedDictionary<string, string>(strings, StringComparer.Ordinal), Json);
            var script = "window.nabu=window.nabu||{};window.nabu.strings=" + json + ";\n";
            var version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(script)))[..16];
            return new Bundle(culture.Name, script, version);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    public sealed record Bundle(string Culture, string Script, string Version);
}

/// <summary>Serves <see cref="ClientStrings"/>: public, and cached for a year when the address carries the current hash.</summary>
internal static class ClientStringsEndpoints
{
    public static IEndpointRouteBuilder MapClientStrings(this IEndpointRouteBuilder app)
    {
        app.MapGet(ClientStrings.RoutePrefix + "{culture}.js", (string culture, string? v, ClientStrings strings, HttpContext context) =>
            {
                if (strings.Get(culture) is not { } bundle)
                {
                    return Results.NotFound();
                }

                context.Response.Headers.CacheControl = v == bundle.Version ? "public, max-age=31536000, immutable" : "no-cache";
                return Results.Text(bundle.Script, "text/javascript; charset=utf-8");
            })
            .AllowAnonymous()
            .ExcludeFromDescription();
        return app;
    }
}
