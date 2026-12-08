using Microsoft.Extensions.Localization;

namespace Nabu.Web.Accounts;

/// <summary>The browser and the system a user agent names, either unknown (null).</summary>
public readonly record struct UserAgentInfo(string? Browser, string? Platform);

/// <summary>
/// SEC-12 (ADR 0038): a friendly name for a signed-in browser, such as "Chrome on Windows", from its user agent. Only
/// the common browsers and systems are told apart, by the tokens they put in their user agent (no library: the list
/// of sessions only needs something people recognise). Browser and system names are proper names, not translated.
/// </summary>
public static class UserAgents
{
    // Order matters: Edge, Opera and Samsung Internet also say "Chrome", Chrome also says "Safari".
    private static readonly (string Token, string Name)[] Browsers =
    [
        ("Edg/", "Edge"), ("EdgA/", "Edge"), ("EdgiOS/", "Edge"),
        ("OPR/", "Opera"), ("OPT/", "Opera"), ("Opera", "Opera"),
        ("SamsungBrowser/", "Samsung Internet"),
        ("Vivaldi/", "Vivaldi"),
        ("YaBrowser/", "Yandex Browser"),
        ("Firefox/", "Firefox"), ("FxiOS/", "Firefox"),
        ("CriOS/", "Chrome"), ("Chromium/", "Chromium"), ("Chrome/", "Chrome"),
        ("Safari/", "Safari"),
    ];

    // iPhones and iPads also say "like Mac OS X", and Android also says "Linux".
    private static readonly (string Token, string Name)[] Platforms =
    [
        ("Windows", "Windows"),
        ("iPhone", "iPhone"), ("iPad", "iPad"), ("iPod", "iPod"),
        ("Android", "Android"),
        ("CrOS", "ChromeOS"),
        ("Macintosh", "macOS"), ("Mac OS X", "macOS"),
        ("Linux", "Linux"),
    ];

    public static UserAgentInfo Parse(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return default;
        }

        var browser = Find(Browsers, userAgent);

        // Safari names itself only together with its version; other agents that say "Safari/" are not Safari.
        if (browser == "Safari" && !userAgent.Contains("Version/", StringComparison.Ordinal))
        {
            browser = null;
        }

        return new UserAgentInfo(browser, Find(Platforms, userAgent));
    }

    /// <summary>"Chrome on Windows", "A browser on Android", "Firefox" or "Unknown browser", in the page's language.</summary>
    public static string Describe(this IStringLocalizer l, string? userAgent)
    {
        ArgumentNullException.ThrowIfNull(l);
        return Parse(userAgent) switch
        {
            { Browser: { } browser, Platform: { } platform } => l["{0} on {1}", browser, platform],
            { Browser: { } browser } => browser,
            { Platform: { } platform } => l["A browser on {0}", platform],
            _ => l["Unknown browser"],
        };
    }

    private static string? Find((string Token, string Name)[] names, string userAgent)
    {
        foreach (var (token, name) in names)
        {
            if (userAgent.Contains(token, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return null;
    }
}
