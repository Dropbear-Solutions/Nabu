using System.IO.Enumeration;

namespace Nabu.Core.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): addresses that Nabu does not have and that attackers' tools ask every web server for: other
/// systems' sign-in pages, configuration files with passwords in them, database dumps. A pattern's <c>*</c> stands for any
/// text, slashes included; upper and lower case, doubled slashes and a slash at the end make no difference. The caller
/// only asks about requests that no page or endpoint of Nabu answers, so a pattern can never catch a real one.
/// </summary>
public sealed class DecoyAddresses(IEnumerable<string> patterns)
{
    /// <summary>
    /// The folder of the hidden link, and the one robots.txt tells crawlers to stay out of: whoever goes there either
    /// ignores robots.txt or reads it to find what is worth stealing.
    /// </summary>
    public const string BaitFolder = "/backup-archive";

    /// <summary>
    /// Only what nobody would type, or a browser ask for, by mistake: not <c>/admin</c>, which a new Owner might try,
    /// nor <c>*.php</c>, which old links to a site that had this address before would match.
    /// </summary>
    public static IReadOnlyList<string> BuiltIn { get; } =
    [
        // Configuration files and keys.
        "*/.env", "*/.env.*", "*/.git/*", "*/.svn/*", "*/.hg/*", "*/.aws/*", "*/.ssh/*", "*/.kube/config", "*/.docker/config.json",
        "*/.htpasswd", "*/.npmrc", "*/.vscode/sftp.json", "*/id_rsa", "*/web.config", "*/appsettings.json", "*/appsettings.*.json",

        // Databases and backups left behind.
        "*/backup.sql", "*/database.sql", "*/db.sql", "*/dump.sql", "*/nabu.sql", "*/nabu.bak", "*/backup.zip", "*/backup.tar.gz",
        BaitFolder, BaitFolder + "/*",

        // Other systems' sign-in pages and well-known holes.
        "*/wp-login.php", "*/wp-admin", "*/wp-admin/*", "*/wp-config.php*", "*/wp-content/*", "*/wp-includes/*", "*/xmlrpc.php",
        "*/phpmyadmin", "*/phpmyadmin/*", "*/adminer.php", "*/phpinfo.php", "*/shell.php", "*/vendor/phpunit/*",
        "*/actuator", "*/actuator/*", "*/jmx-console*", "*/manager/html", "*/solr/admin/*", "*/server-status", "*/cgi-bin/*",
        "*/boaform/*", "*/HNAP1", "*/_ignition/*", "*/telescope/requests", "*/elmah.axd", "*/trace.axd",

        // Parts of the API that sound interesting and do not exist.
        "/api/v1/internal/*", "/api/v1/debug/*",
    ];

    private readonly string[] _patterns = [.. patterns.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// What is wrong with a pattern of the operator's, or null: it starts with <c>/</c> or <c>*</c> and says enough to
    /// mean something (three characters besides slashes and wildcards).
    /// </summary>
    public static string? Problem(string? pattern)
    {
        var text = (pattern ?? string.Empty).Trim();
        return !text.StartsWith('/') && !text.StartsWith('*') ? $"'{text}' must start with / or *."
            : text.Count(c => c is not ('/' or '*' or '?')) < 3 ? $"'{text}' is too short to tell a decoy from anything else."
            : null;
    }

    /// <summary>Whether <paramref name="path"/>, decoded and with its leading slash, is a decoy.</summary>
    public bool Contains(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var normal = Normalize(path);
        return _patterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, normal, ignoreCase: true));
    }

    private static string Normalize(string path)
    {
        var text = path.Trim();
        while (text.Contains("//", StringComparison.Ordinal))
        {
            text = text.Replace("//", "/", StringComparison.Ordinal);
        }

        return text.Length > 1 ? text.TrimEnd('/') : text;
    }
}
