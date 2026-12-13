using System.Diagnostics.CodeAnalysis;
using Nabu.Core.Guides;
using Nabu.Core.Privacy;

namespace Nabu.Core.Library;

/// <summary>
/// GUI-01 (ADR 0076): the site or page a client looks for guides about, as the browser extension's side panel sends it:
/// a host name (<c>app.example.com</c>) or a web page's address (<c>https://app.example.com/expenses/new</c>); the
/// person chooses which in the extension's settings, and the server works with either. Either way the guides are those
/// recorded on the host (<see cref="Guide.SourceDomain"/>) or with any step on it (<see cref="Step.PageHost"/>). With
/// an address, <see cref="Page"/> is the page without its
/// query and fragment, which change from visit to visit, and guides with a step on that page come first.
/// </summary>
/// <param name="Host">The host in lower case and its ASCII form, as recorded guides keep it.</param>
/// <param name="Page">With an address: its scheme, host, port and path (<c>https://app.example.com/expenses/new</c>).</param>
public sealed record GuideSite(string Host, string? Page)
{
    /// <summary>A host name or an http or https address; false for anything else (a pattern, another scheme, a user name).</summary>
    public static bool TryParse(string? value, [NotNullWhen(true)] out GuideSite? site)
    {
        site = null;
        var text = value?.Trim() ?? string.Empty;
        if (text.Length is 0 or > Step.PageUrlMaxLength || text.Contains('*', StringComparison.Ordinal)
            || !SitePatterns.TryNormalize(text, out var host) || host.Length > Guide.SourceDomainMaxLength)
        {
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            // A host name, perhaps with a path someone typed after it: only the host counts.
            site = new GuideSite(host, null);
            return true;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        site = new GuideSite(host, $"{uri.Scheme}://{host}{port}{uri.AbsolutePath}");
        return true;
    }
}
