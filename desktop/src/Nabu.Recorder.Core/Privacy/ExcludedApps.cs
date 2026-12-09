namespace Nabu.Recorder.Core.Privacy;

/// <summary>
/// DSK-07 (ADR 0068): apps the recorder never captures. When one comes to the front, the step says "Used <i>app</i>"
/// and has no screenshot, no window title and no controls; clicks and keys in it are not recorded. Password managers
/// and Windows' own credential prompt are excluded by default; an organisation adds more by policy (DSK-11) and a
/// person in the settings. Entries are process names, with or without <c>.exe</c>, ignoring case; a trailing <c>*</c>
/// matches any name that starts with what is before it (<c>KeePass*</c>).
/// </summary>
public sealed class ExcludedApps
{
    /// <summary>Password managers and the Windows credential prompt (the program behind "Enter your credentials").</summary>
    public static IReadOnlyList<string> Defaults { get; } =
    [
        "KeePass",
        "KeePassXC",
        "1Password",
        "Bitwarden",
        "LastPass",
        "Dashlane",
        "Keeper",
        "KeeperPasswordManager",
        "Enpass",
        "RoboForm",
        "CredentialUIBroker",
    ];

    /// <summary>The most entries an organisation or a person can add.</summary>
    public const int MaxEntries = 200;

    /// <summary>The longest entry, the longest process name Windows allows with a margin.</summary>
    public const int MaxEntryLength = 260;

    private readonly HashSet<string> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _prefixes = [];

    public ExcludedApps(IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries.Select(Normalize).OfType<string>().Take(MaxEntries + Defaults.Count))
        {
            if (entry.EndsWith('*'))
            {
                _prefixes.Add(entry.TrimEnd('*'));
            }
            else
            {
                _exact.Add(entry);
            }
        }
    }

    /// <summary>The defaults and <paramref name="added"/>.</summary>
    public static ExcludedApps WithDefaults(IEnumerable<string>? added = null) => new(Defaults.Concat(added ?? []));

    /// <summary>The entries, as matched (normalised, without duplicates).</summary>
    public IReadOnlyList<string> Entries => [.. _exact.Order(StringComparer.OrdinalIgnoreCase), .. _prefixes.Select(p => p + "*")];

    /// <summary>Whether the program <paramref name="processName"/> (a file name or path, with or without <c>.exe</c>) is excluded.</summary>
    public bool IsExcluded(string? processName)
    {
        var name = ProcessName(processName);
        if (name is null)
        {
            return false;
        }

        return _exact.Contains(name) || _prefixes.Exists(p => p.Length > 0 && name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A program's name as steps carry it: the file name of a path, without <c>.exe</c>; null when there is none.</summary>
    public static string? ProcessName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var name = path.Trim();
        var slash = name.LastIndexOfAny(['\\', '/']);
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        name = name.Trim();
        return name.Length == 0 ? null : name;
    }

    /// <summary>An entry as matched; null for one that is empty, too long or holds characters no file name has.</summary>
    public static string? Normalize(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry) || entry.Length > MaxEntryLength)
        {
            return null;
        }

        var trimmed = entry.Trim();
        var wildcard = trimmed.EndsWith('*');
        var name = ProcessName(wildcard ? trimmed.TrimEnd('*') : trimmed);
        if (name is null || name.IndexOfAny([.. Path.GetInvalidFileNameChars(), '*', '?', '<', '>', '|', ':', '"']) >= 0)
        {
            return null;
        }

        return wildcard ? name + "*" : name;
    }
}
