namespace Nabu.Core.Workspaces;

/// <summary>
/// SHR-06 (ADR 0060): the sites that may show a workspace's guides in a frame, written as origins for the
/// <c>frame-ancestors</c> of a Content Security Policy: <c>https://host</c> with an optional port, and an optional
/// <c>*.</c> before a host of two labels or more. Plain <c>http</c> only for the computer itself (testing).
/// </summary>
public static class EmbedSites
{
    public const int Max = 20;

    /// <summary>The sites in <paramref name="text"/> (one per line, or separated by spaces or commas), each once, in order; null when one is not a site.</summary>
    public static IReadOnlyList<string>? Parse(string? text)
    {
        var sites = new List<string>();
        foreach (var part in (text ?? string.Empty).Split(['\n', '\r', ' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Normalise(part) is not { } site)
            {
                return null;
            }

            if (!sites.Contains(site, StringComparer.Ordinal))
            {
                sites.Add(site);
            }
        }

        return sites;
    }

    /// <summary>One site as <c>scheme://host[:port]</c>, lower case, or null.</summary>
    public static string? Normalise(string? value)
    {
        var candidate = (value ?? string.Empty).Trim().TrimEnd('/');
        var wildcard = false;
        if (candidate.StartsWith("https://*.", StringComparison.OrdinalIgnoreCase))
        {
            wildcard = true;
            candidate = "https://" + candidate["https://*.".Length..];
        }

        if (candidate.Length is 0 or > 253 || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && !wildcard))
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4)
            || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0
            || candidate.Contains('*', StringComparison.Ordinal))
        {
            return null;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        if (wildcard && (uri.HostNameType != UriHostNameType.Dns || !host.Contains('.', StringComparison.Ordinal)))
        {
            return null;
        }

        return $"{uri.Scheme}://{(wildcard ? "*." : string.Empty)}{host}{(uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))}";
    }
}
