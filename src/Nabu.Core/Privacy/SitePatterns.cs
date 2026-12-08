using System.Globalization;

namespace Nabu.Core.Privacy;

/// <summary>
/// CAP-16 (ADR 0046): a site in a list of blocked or allowed sites, as the browser extension matches it. A pattern is a
/// host (<c>intranet.example</c>, that host only) or a host with every host under it (<c>*.bank.example</c>, which
/// also matches <c>bank.example</c> itself, as the browser's own match patterns do). Hosts are compared in lower case
/// and in their ASCII form (<c>xn--…</c> for international names); ports, schemes and paths play no part. The extension
/// has the same rules in <c>src/extension/src/shared/sites.ts</c>, with the same tests.
/// </summary>
public static class SitePatterns
{
    /// <summary>The longest host a name server allows, plus the <c>*.</c>.</summary>
    public const int MaxLength = 255;

    private static readonly IdnMapping Idn = new() { AllowUnassigned = false, UseStd3AsciiRules = true };

    /// <summary>
    /// The pattern as it is stored and matched, from what a person typed: a host, <c>*.</c> and a host, or a web
    /// address (whose host is used). False for anything else, such as a lone <c>*</c>, a wildcard in the middle, a
    /// wildcard before an IP address, or a name that is not a host.
    /// </summary>
    public static bool TryNormalize(string? value, out string pattern)
    {
        pattern = string.Empty;
        var text = value?.Trim() ?? string.Empty;
        if (text.Length is 0 or > 2048)
        {
            return false;
        }

        // A scheme may come first (https://*.bank.example/login); the wildcard is the start of the host.
        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        var scheme = schemeEnd >= 0 ? text[..(schemeEnd + 3)] : "https://";
        var rest = schemeEnd >= 0 ? text[(schemeEnd + 3)..] : text;
        var wildcard = rest.StartsWith("*.", StringComparison.Ordinal);
        if (wildcard)
        {
            rest = rest[2..];
        }

        if (!Uri.TryCreate(scheme + rest, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        string host;
        switch (uri.HostNameType)
        {
            case UriHostNameType.Dns:
                try
                {
                    // Labels of letters, digits and hyphens only, in their ASCII form.
                    host = Idn.GetAscii(uri.IdnHost.TrimEnd('.')).ToLowerInvariant();
                }
                catch (ArgumentException)
                {
                    return false;
                }

                break;
            case UriHostNameType.IPv4 or UriHostNameType.IPv6 when !wildcard:
                // An address has nothing under it. IPv6 keeps its brackets, as a browser writes the host.
                host = uri.Host.ToLowerInvariant();
                break;
            default:
                return false;
        }

        pattern = wildcard ? "*." + host : host;
        return host.Length > 0 && pattern.Length <= MaxLength;
    }

    /// <summary>Whether <paramref name="host"/> (as a browser gives it: lower case, ASCII) is matched by a normalised pattern.</summary>
    public static bool Matches(string pattern, string host)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(host);
        var name = host.TrimEnd('.').ToLowerInvariant();
        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var root = pattern[2..];
            return string.Equals(name, root, StringComparison.Ordinal) || name.EndsWith("." + root, StringComparison.Ordinal);
        }

        return string.Equals(name, pattern, StringComparison.Ordinal);
    }
}
