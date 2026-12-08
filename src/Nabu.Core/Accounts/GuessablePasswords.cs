using System.Text;

namespace Nabu.Core.Accounts;

/// <summary>Why a password is too easy to guess.</summary>
public enum PasswordWeakness
{
    None,

    /// <summary>A common password, or a common word with a few digits or symbols around it.</summary>
    Common,

    /// <summary>Mostly a run along the keyboard or the alphabet, or a short piece repeated.</summary>
    Pattern,

    /// <summary>Mostly the person's name, their email address or the name of the site.</summary>
    Personal,
}

/// <summary>
/// NFR-09 (ADR 0073): turns down passwords that are easy to guess, as NIST SP 800-63B and OWASP ASVS 5.0 (6.2.4 and
/// 6.2.11) ask, instead of composition rules. Ignoring case, a password is too easy to guess when it is
/// <list type="bullet">
/// <item>on the block list, or a block-listed word with at most <see cref="MaxAffixLength"/> digits, symbols or spaces
/// around it ("Summer2024!"), also with look-alike characters read as letters ("P@ssw0rd");</item>
/// <item>mostly a run along a keyboard row or the alphabet ("qwertyuiop12", "987654321"), or a short piece repeated
/// ("abcabcabc"): the run covers at least half of it and leaves at most <see cref="MaxAffixLength"/> characters;</item>
/// <item>made of context words (the person's name, their email address, "nabu") and at most
/// <see cref="MaxAffixLength"/> other characters.</item>
/// </list>
/// </summary>
public static class GuessablePasswords
{
    /// <summary>Characters next to a guessable word or run that still leave the password guessable ("2024!" in "Summer2024!").</summary>
    public const int MaxAffixLength = 6;

    /// <summary>Parts of a name or an address shorter than this are not context words: they would match too much.</summary>
    public const int MinContextWordLength = 3;

    /// <summary>
    /// The words every check uses: Nabu's own name and passwords so common that no list should miss them. The
    /// operator's block list (<c>Identity:Password:BlockListPath</c>) adds to these.
    /// </summary>
    public static IReadOnlyList<string> BuiltInWords { get; } =
    [
        "nabu", "password", "passwort", "motdepasse", "contrasena", "wachtwoord", "losenord", "salasana", "haslo",
        "qwerty", "qwertz", "azerty", "letmein", "welcome", "iloveyou", "loveyou", "admin", "administrator", "root",
        "toor", "guest", "login", "logon", "secret", "changeme", "default", "test", "testing", "tester", "demo",
        "user", "username", "master", "access", "monkey", "dragon", "shadow", "sunshine", "princess", "football",
        "baseball", "soccer", "hockey", "basketball", "superman", "batman", "starwars", "pokemon", "freedom",
        "whatever", "trustno", "trustnoone", "abc", "abcd", "iloveu", "lovely", "love", "hello", "computer",
        "internet", "killer", "hunter", "ranger", "buster", "tigger", "charlie", "pepper", "ginger", "cookie",
        "cheese", "chocolate", "summer", "winter", "spring", "autumn", "january", "february", "march", "april",
        "june", "july", "august", "september", "october", "november", "december", "monday", "tuesday", "wednesday",
        "thursday", "friday", "saturday", "sunday", "company", "office", "work", "guide", "guides", "manual",
        "google", "apple", "microsoft", "windows", "linux", "mustang", "ferrari", "liverpool", "chelsea", "arsenal",
        "london", "secure", "security", "private", "corporate", "temp", "temporary", "newpassword", "mypassword",
        "opensesame", "correcthorsebatterystaple", "passphrase", "baby", "angel", "flower", "beautiful", "family",
        "friends", "blessed", "matrix", "orange", "banana", "purple", "silver", "golden",
    ];

    // Keyboard rows and columns (QWERTY, QWERTZ, AZERTY), the alphabet, the digits and the shifted digits. Each is
    // read forwards and backwards, and round the end ("7890123").
    private static readonly string[] Runs =
    [
        "abcdefghijklmnopqrstuvwxyz",
        "0123456789",
        "qwertyuiop", "asdfghjkl", "zxcvbnm", "qwertzuiop", "yxcvbnm", "azertyuiop", "qsdfghjklm", "wxcvbn",
        "1qaz2wsx3edc4rfv5tgb6yhn7ujm8ik9ol0p", "qazwsxedcrfvtgbyhnujmikolp", "zaq1xsw2cde3vfr4bgt5nhy6mju7ki8lo9p0",
        "1q2w3e4r5t6y7u8i9o0p", "q1w2e3r4t5y6u7i8o9p0", "!@#$%^&*()", "qweasdzxc", "1qazxsw2",
    ];

    private static readonly string[] RunsBothWays = [.. Runs.SelectMany(r => new[] { r + r, string.Concat((r + r).Reverse()) })];

    // Look-alike characters read as letters; '1' is read as both 'i' and 'l'.
    private static readonly Dictionary<char, char> LookAlikes = new()
    {
        ['@'] = 'a', ['4'] = 'a', ['8'] = 'b', ['('] = 'c', ['3'] = 'e', ['6'] = 'g', ['9'] = 'g', ['!'] = 'i',
        ['1'] = 'i', ['|'] = 'l', ['0'] = 'o', ['5'] = 's', ['$'] = 's', ['7'] = 't', ['+'] = 't', ['2'] = 'z',
    };

    /// <summary>The form passwords, words and list entries are compared in: compatibility-normalized and lower-case.</summary>
    public static string Normalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
    }

    /// <summary>
    /// The context words of an account (ASVS 6.2.11): "nabu"; the email address and its domain; the address's local
    /// part and the first label of its domain, each also split at dots, dashes, underscores, plus signs and spaces, and
    /// without digits; each word of the display name, and the whole name run together; and <paramref name="extra"/>,
    /// split the same way. Words shorter than
    /// <see cref="MinContextWordLength"/> are left out. Longest first.
    /// </summary>
    public static IReadOnlyList<string> ContextWords(string? email, string? displayName, IEnumerable<string>? extra = null)
    {
        var words = new HashSet<string>(StringComparer.Ordinal) { "nabu" };
        if (!string.IsNullOrWhiteSpace(email))
        {
            var address = Normalize(email.Trim());
            Add(words, address);
            var at = address.LastIndexOf('@');
            AddWithParts(words, at > 0 ? address[..at] : address);
            if (at > 0 && at < address.Length - 1)
            {
                var domain = address[(at + 1)..];
                Add(words, domain);
                var dot = domain.IndexOf('.', StringComparison.Ordinal);
                AddWithParts(words, dot > 0 ? domain[..dot] : domain);
            }
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            var parts = Normalize(displayName).Split([' ', '\t', '.', '-', '\'', ','], StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                Add(words, part);
            }

            Add(words, string.Concat(parts));
        }

        foreach (var word in extra ?? [])
        {
            if (!string.IsNullOrWhiteSpace(word))
            {
                AddWithParts(words, Normalize(word.Trim()));
            }
        }

        return [.. words.OrderByDescending(w => w.Length).ThenBy(w => w, StringComparer.Ordinal)];
    }

    /// <summary>
    /// How <paramref name="password"/> is too easy to guess, or <see cref="PasswordWeakness.None"/>.
    /// <paramref name="isBlocked"/> answers for normalized words (see <see cref="Normalize"/>).
    /// </summary>
    public static PasswordWeakness Check(string password, IReadOnlyCollection<string> contextWords, Func<string, bool> isBlocked)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(contextWords);
        ArgumentNullException.ThrowIfNull(isBlocked);
        var value = Normalize(password);
        if (value.Length == 0)
        {
            return PasswordWeakness.None;
        }

        if (IsCommon(value, isBlocked))
        {
            return PasswordWeakness.Common;
        }

        if (IsPattern(value))
        {
            return PasswordWeakness.Pattern;
        }

        return IsPersonal(value, contextWords) ? PasswordWeakness.Personal : PasswordWeakness.None;
    }

    /// <summary>The password, or the password without some of the digits, symbols and spaces at its ends, is blocked.</summary>
    private static bool IsCommon(string value, Func<string, bool> isBlocked)
    {
        var leading = 0;
        while (leading < value.Length && !char.IsLetter(value[leading]))
        {
            leading++;
        }

        var trailing = 0;
        while (trailing < value.Length - leading && !char.IsLetter(value[value.Length - 1 - trailing]))
        {
            trailing++;
        }

        for (var start = 0; start <= Math.Min(leading, MaxAffixLength); start++)
        {
            for (var end = 0; end <= Math.Min(trailing, MaxAffixLength - start); end++)
            {
                if (start + end >= value.Length)
                {
                    break;
                }

                foreach (var reading in Readings(value[start..^end]))
                {
                    if (isBlocked(reading))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>The text as typed, and read with look-alike characters as letters ('1' as 'i' and as 'l').</summary>
    private static IEnumerable<string> Readings(string value)
    {
        yield return value;
        if (!value.Any(LookAlikes.ContainsKey))
        {
            yield break;
        }

        var asI = new StringBuilder(value.Length);
        var asL = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            asI.Append(LookAlikes.TryGetValue(c, out var letter) ? letter : c);
            asL.Append(c == '1' ? 'l' : LookAlikes.TryGetValue(c, out letter) ? letter : c);
        }

        var i = asI.ToString();
        yield return i;
        var l = asL.ToString();
        if (!string.Equals(l, i, StringComparison.Ordinal))
        {
            yield return l;
        }
    }

    /// <summary>The longest run or repetition covers at least half of the password and leaves at most a few characters.</summary>
    private static bool IsPattern(string value)
    {
        var longest = Math.Max(LongestRepetition(value), LongestRun(value));
        return longest >= 4 && longest * 2 >= value.Length && value.Length - longest <= MaxAffixLength;
    }

    /// <summary>The longest part made of one piece at least twice over ("abcabcab", "1111").</summary>
    private static int LongestRepetition(string value)
    {
        var longest = 0;
        for (var unit = 1; unit <= value.Length / 2; unit++)
        {
            var matching = 0;
            for (var i = unit; i < value.Length; i++)
            {
                matching = value[i] == value[i - unit] ? matching + 1 : 0;
                if (matching >= unit)
                {
                    longest = Math.Max(longest, matching + unit);
                }
            }
        }

        return longest;
    }

    /// <summary>The longest part that follows a keyboard row or column, the alphabet or the digits, either way.</summary>
    private static int LongestRun(string value)
    {
        var longest = 0;
        var previous = new int[value.Length + 1];
        var current = new int[value.Length + 1];
        foreach (var run in RunsBothWays)
        {
            Array.Clear(previous);
            foreach (var r in run)
            {
                for (var i = 1; i <= value.Length; i++)
                {
                    current[i] = value[i - 1] == r ? previous[i - 1] + 1 : 0;
                    longest = Math.Max(longest, current[i]);
                }

                (previous, current) = (current, previous);
            }
        }

        return longest;
    }

    private static bool IsPersonal(string value, IReadOnlyCollection<string> contextWords)
    {
        var rest = value;
        var removed = false;
        foreach (var word in contextWords)
        {
            if (word.Length >= MinContextWordLength && rest.Contains(word, StringComparison.Ordinal))
            {
                rest = rest.Replace(word, string.Empty, StringComparison.Ordinal);
                removed = true;
            }
        }

        return removed && rest.Length <= MaxAffixLength;
    }

    private static void AddWithParts(HashSet<string> words, string value)
    {
        Add(words, value);
        Add(words, StripDigits(value));
        foreach (var part in value.Split(['.', '-', '_', '+', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            Add(words, part);
            Add(words, StripDigits(part));
        }
    }

    private static string StripDigits(string value) => string.Concat(value.Where(c => !char.IsDigit(c)));

    private static void Add(HashSet<string> words, string word)
    {
        if (word.Length >= MinContextWordLength)
        {
            words.Add(word);
        }
    }
}
