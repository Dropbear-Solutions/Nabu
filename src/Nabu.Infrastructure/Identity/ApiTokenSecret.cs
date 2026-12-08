using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Nabu.Infrastructure.Identity;

/// <summary>A token string that looks like one of Nabu's: its kind and the hash it is stored under.</summary>
public sealed record ParsedApiToken(ApiTokenKind Kind, byte[] Hash);

/// <summary>A token just made: the secret (shown once, never stored), its hash and its prefix.</summary>
public sealed record NewApiTokenSecret(string Token, byte[] Hash, string Prefix);

/// <summary>
/// SEC-08 (ADR 0037): the format of personal access tokens and workspace API keys. A token is <c>nabu_pat_</c> or
/// <c>nabu_key_</c> followed by 43 base64url characters from 32 random bytes, so scanners can find leaked ones and
/// people can tell them apart. Only the SHA-256 of the whole token is stored; its first 13 characters
/// (<see cref="PrefixLength"/>, such as <c>nabu_pat_AbCd</c>) are kept to show which token is which.
/// </summary>
public static class ApiTokenSecret
{
    public const string PersonalPrefix = "nabu_pat_";

    public const string KeyPrefix = "nabu_key_";

    /// <summary>The characters of 32 random bytes in base64url, without padding.</summary>
    public const int SecretLength = 43;

    public const int TokenLength = 9 + SecretLength;

    /// <summary>The start of a token shown in lists: the kind and four characters of the secret.</summary>
    public const int PrefixLength = 13;

    public static NewApiTokenSecret Create(ApiTokenKind kind)
    {
        var token = PrefixOf(kind) + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return new NewApiTokenSecret(token, Hash(token), token[..PrefixLength]);
    }

    /// <summary>True when the bearer value is meant to be one of Nabu's tokens (well formed or not), not another scheme's.</summary>
    public static bool HasTokenPrefix(string? value) =>
        value is not null && (value.StartsWith(PersonalPrefix, StringComparison.Ordinal) || value.StartsWith(KeyPrefix, StringComparison.Ordinal));

    /// <summary>The kind and hash of a well-formed token; null for anything that cannot be one (without touching the database).</summary>
    public static ParsedApiToken? TryParse(string? value)
    {
        if (value is not { Length: TokenLength })
        {
            return null;
        }

        ApiTokenKind kind;
        if (value.StartsWith(PersonalPrefix, StringComparison.Ordinal))
        {
            kind = ApiTokenKind.Personal;
        }
        else if (value.StartsWith(KeyPrefix, StringComparison.Ordinal))
        {
            kind = ApiTokenKind.WorkspaceKey;
        }
        else
        {
            return null;
        }

        var secret = value.AsSpan(TokenLength - SecretLength);
        foreach (var c in secret)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            {
                return null;
            }
        }

        return new ParsedApiToken(kind, Hash(value));
    }

    public static string PrefixOf(ApiTokenKind kind) => kind == ApiTokenKind.WorkspaceKey ? KeyPrefix : PersonalPrefix;

    /// <summary>SHA-256 of the whole token, prefix included.</summary>
    public static byte[] Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return SHA256.HashData(Encoding.ASCII.GetBytes(token));
    }
}
