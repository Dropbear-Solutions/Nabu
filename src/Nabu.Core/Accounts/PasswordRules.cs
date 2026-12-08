namespace Nabu.Core.Accounts;

/// <summary>One password requirement, as shown to the user and checked in the browser and on the server.</summary>
public enum PasswordRule
{
    Length,
    UniqueChars,
    Digit,
    Lowercase,
    Uppercase,
    NonAlphanumeric,
}

/// <summary>
/// SEC-17: the active password policy (from <c>Identity:Password</c>). The pages list <see cref="Describe"/>, the
/// browser check (<c>wwwroot/js/password-rules.js</c>) evaluates the same JSON, and <see cref="Unmet"/> mirrors
/// ASP.NET Identity's <c>PasswordValidator</c> exactly (a unit test keeps the two in step).
/// </summary>
public sealed record PasswordRules(
    int RequiredLength,
    int RequiredUniqueChars,
    bool RequireDigit,
    bool RequireLowercase,
    bool RequireUppercase,
    bool RequireNonAlphanumeric)
{
    /// <summary>
    /// The rules in force, in the order the pages list them. The pages word each one in the reader's language
    /// (L10N-01), with <see cref="RequiredLength"/> and <see cref="RequiredUniqueChars"/> as its numbers.
    /// </summary>
    public IReadOnlyList<PasswordRule> Describe()
    {
        var rules = new List<PasswordRule> { PasswordRule.Length };
        if (RequiredUniqueChars > 1)
        {
            rules.Add(PasswordRule.UniqueChars);
        }

        if (RequireLowercase)
        {
            rules.Add(PasswordRule.Lowercase);
        }

        if (RequireUppercase)
        {
            rules.Add(PasswordRule.Uppercase);
        }

        if (RequireDigit)
        {
            rules.Add(PasswordRule.Digit);
        }

        if (RequireNonAlphanumeric)
        {
            rules.Add(PasswordRule.NonAlphanumeric);
        }

        return rules;
    }

    /// <summary>The rules <paramref name="password"/> does not meet; empty when it is acceptable.</summary>
    public IReadOnlyList<PasswordRule> Unmet(string? password)
    {
        password ??= string.Empty;
        var unmet = new List<PasswordRule>();
        if (string.IsNullOrWhiteSpace(password) || password.Length < RequiredLength)
        {
            unmet.Add(PasswordRule.Length);
        }

        if (RequiredUniqueChars >= 1 && password.Distinct().Count() < RequiredUniqueChars)
        {
            unmet.Add(PasswordRule.UniqueChars);
        }

        if (RequireLowercase && !password.Any(IsLower))
        {
            unmet.Add(PasswordRule.Lowercase);
        }

        if (RequireUppercase && !password.Any(IsUpper))
        {
            unmet.Add(PasswordRule.Uppercase);
        }

        if (RequireDigit && !password.Any(IsDigit))
        {
            unmet.Add(PasswordRule.Digit);
        }

        if (RequireNonAlphanumeric && password.All(IsLetterOrDigit))
        {
            unmet.Add(PasswordRule.NonAlphanumeric);
        }

        return unmet;
    }

    // ASCII-only, exactly as Identity's PasswordValidator defines them.
    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private static bool IsLower(char c) => c is >= 'a' and <= 'z';

    private static bool IsUpper(char c) => c is >= 'A' and <= 'Z';

    private static bool IsLetterOrDigit(char c) => IsUpper(c) || IsLower(c) || IsDigit(c);
}
