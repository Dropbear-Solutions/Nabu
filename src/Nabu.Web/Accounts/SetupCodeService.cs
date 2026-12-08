using System.Security.Cryptography;
using System.Text;
using Nabu.Infrastructure.Configuration;

namespace Nabu.Web.Accounts;

/// <summary>
/// ADR 0003: while the installation has no accounts, creating the first one (who becomes Owner) needs a one-time
/// code printed in the server log, so a freshly exposed instance cannot be claimed by a stranger.
/// </summary>
public sealed partial class SetupCodeService(IPublicUrls urls, ILogger<SetupCodeService> logger) : IDisposable
{
    // Crockford base32: no I, L, O or U, so the code is easy to read from a log and type.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int Length = 12;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _code;

    /// <summary>True while the first account has not been created.</summary>
    public bool IsActive => Volatile.Read(ref _code) is not null;

    /// <summary>Creates a new code and writes it to the log.</summary>
    public void Issue()
    {
        var chars = new char[Length];
        for (var i = 0; i < Length; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        var code = new string(chars);
        Volatile.Write(ref _code, code);
        LogSetupCode(urls.Absolute("/Setup"), $"{code[..4]}-{code[4..8]}-{code[8..]}");
    }

    public bool Matches(string? input)
    {
        var expected = Volatile.Read(ref _code);
        if (expected is null || input is null)
        {
            return false;
        }

        var normalized = Normalize(input);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(normalized), Encoding.ASCII.GetBytes(expected));
    }

    /// <summary>The first account exists: the code can never be used again.</summary>
    public void Retire() => Volatile.Write(ref _code, null);

    /// <summary>Runs first-account creation one request at a time.</summary>
    public async Task<T> RunExclusiveAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    internal static string Normalize(string input)
    {
        var builder = new StringBuilder(Length);
        foreach (var c in input.ToUpperInvariant())
        {
            var mapped = c switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                _ => c,
            };
            if (Alphabet.Contains(mapped, StringComparison.Ordinal))
            {
                builder.Append(mapped);
            }
        }

        return builder.ToString();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nabu has no accounts yet. To create the first account (the workspace owner), open {SetupUrl} and enter the one-time setup code: {SetupCode}")]
    private partial void LogSetupCode(Uri setupUrl, string setupCode);
}
