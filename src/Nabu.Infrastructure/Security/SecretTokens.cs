using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Nabu.Infrastructure.Security;

/// <summary>
/// 256-bit random tokens for invitations (USR-04) and share links (SHR-02). Only a SHA-256 hash is used to find one,
/// so a copy of the database does not reveal working tokens.
/// </summary>
internal static class SecretTokens
{
    public const int TokenLength = 43; // base64url of 32 bytes

    public static (string Token, byte[] Hash) Create()
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return (token, Hash(token));
    }

    /// <summary>The hash of a well-formed token, or null for anything that cannot be one.</summary>
    public static byte[]? TryHash(string? token) =>
        token is { Length: TokenLength } && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? Hash(token) : null;

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));
}
