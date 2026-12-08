using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Accounts;

namespace Nabu.Infrastructure.Identity;

/// <summary>ASVS 11.4.2 (ADR 0073): how passwords are hashed.</summary>
public static class PasswordHashing
{
    /// <summary>
    /// PBKDF2-HMAC-SHA512 iterations, as the OWASP Password Storage Cheat Sheet recommends (ASP.NET Identity's own
    /// default is 100,000). A password hashed with fewer is hashed again when its owner next signs in.
    /// </summary>
    public const int IterationCount = 210_000;
}

/// <summary>NFR-09 (ADR 0073): <c>Identity:Password</c> settings beyond ASP.NET Identity's own.</summary>
public sealed class PasswordCheckOptions
{
    /// <summary>
    /// An optional UTF-8 text file of more passwords and words to turn down, one on each line; blank lines and lines
    /// that start with '#' are skipped. A word also turns down itself with a few digits or symbols around it.
    /// </summary>
    public string? BlockListPath { get; set; }
}

/// <summary>Refuses a block list that cannot be read, at start-up.</summary>
internal sealed class PasswordCheckOptionsValidator : IValidateOptions<PasswordCheckOptions>
{
    public ValidateOptionsResult Validate(string? name, PasswordCheckOptions options) =>
        string.IsNullOrWhiteSpace(options.BlockListPath) || File.Exists(options.BlockListPath)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(string.Create(CultureInfo.InvariantCulture, $"{IdentityPolicy.PasswordSection}:BlockListPath is '{options.BlockListPath}', but there is no such file."));
}

/// <summary>
/// NFR-09 (ADR 0073): the passwords and words <see cref="GuessablePasswords"/> turns down: its built-in words and the
/// operator's list (<see cref="PasswordCheckOptions.BlockListPath"/>), read once, normalized and kept in memory.
/// </summary>
public sealed partial class PasswordBlockList
{
    private readonly HashSet<string> _words;

    public PasswordBlockList(IOptions<PasswordCheckOptions> options, ILogger<PasswordBlockList> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _words = new HashSet<string>(GuessablePasswords.BuiltInWords.Select(GuessablePasswords.Normalize), StringComparer.Ordinal);
        var path = options.Value.BlockListPath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var before = _words.Count;
            foreach (var word in Read(File.ReadLines(path, Encoding.UTF8)))
            {
                _words.Add(word);
            }

            LogLoaded(logger, _words.Count - before, path);
        }
    }

    /// <summary>The number of words on the list.</summary>
    public int Count => _words.Count;

    /// <summary>Whether <paramref name="word"/> (normalized, see <see cref="GuessablePasswords.Normalize"/>) is on the list.</summary>
    public bool Contains(string word) => _words.Contains(word);

    /// <summary>The words of a block-list file: trimmed, normalized, without blank and '#' lines.</summary>
    internal static IEnumerable<string> Read(IEnumerable<string> lines) =>
        lines.Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(GuessablePasswords.Normalize);

    [LoggerMessage(Level = LogLevel.Information, Message = "Password block list: {Count} words added from {Path}")]
    private static partial void LogLoaded(ILogger logger, int count, string path);
}
