using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace Nabu.Infrastructure.Webhooks;

/// <summary>
/// EXT-03 (ADR 0065): webhook messages are signed as Standard Webhooks (standardwebhooks.com) sign them, so receivers
/// can check them with that project's libraries: <c>webhook-signature: v1,&lt;base64 HMAC-SHA256 of
/// "{webhook-id}.{webhook-timestamp}.{body}"&gt;</c>, under a key written <c>whsec_&lt;base64&gt;</c>.
/// </summary>
public static class WebhookSignatures
{
    public const string SecretPrefix = "whsec_";

    /// <summary>The key's size: 256 bits, the size of the hash.</summary>
    public const int KeyBytes = 32;

    /// <summary>EXT-03: the header of <see cref="NabuSignature"/>.</summary>
    public const string NabuSignatureHeader = "X-Nabu-Signature";

    public static string NewSecret() => SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeyBytes));

    /// <summary>One signature: <c>v1,</c> and the base64 of the HMAC-SHA256.</summary>
    public static string Sign(string secret, string messageId, long timestamp, string body)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(messageId);
        ArgumentNullException.ThrowIfNull(body);
        var content = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{messageId}.{timestamp}.{body}"));
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(Key(secret), content));
    }

    /// <summary>
    /// EXT-03 (the brief's header, beside the Standard Webhooks ones): <c>t=&lt;timestamp&gt;,v1=&lt;hex&gt;</c>, where
    /// the hex is the lower-case HMAC-SHA256 of <c>"{timestamp}.{body}"</c> under the same key as
    /// <see cref="Sign"/>, one <c>v1</c> per key while an old key still signs (ADR 0065). The timestamp is the
    /// <c>webhook-timestamp</c> of the same try, for receivers to refuse old messages. A receiver that checks the
    /// timestamp is a recent whole number cannot be given one signature as the other: here the text signed starts with
    /// that number, there with the message's id (a GUID, with hyphens), whose timestamp would be the body's <c>{"type</c>.
    /// </summary>
    public static string NabuSignature(IEnumerable<string> secrets, long timestamp, string body)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(body);
        var t = timestamp.ToString(CultureInfo.InvariantCulture);
        var content = Encoding.UTF8.GetBytes(t + "." + body);
        var header = new StringBuilder("t=").Append(t);
        foreach (var secret in secrets)
        {
            ArgumentNullException.ThrowIfNull(secret);
            header.Append(",v1=").Append(Convert.ToHexStringLower(HMACSHA256.HashData(Key(secret), content)));
        }

        return header.ToString();
    }

    private static byte[] Key(string secret)
    {
        if (!secret.StartsWith(SecretPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("A webhook key starts with whsec_.", nameof(secret));
        }

        return Convert.FromBase64String(secret[SecretPrefix.Length..]);
    }
}

/// <summary>Keeps webhook keys encrypted with the server's Data Protection keys: Nabu needs them back to sign.</summary>
public sealed class WebhookSecrets(IDataProtectionProvider dataProtection)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector("Nabu.Webhooks.Secret.v1");

    public string Protect(string secret) => _protector.Protect(secret);

    public string Unprotect(string stored) => _protector.Unprotect(stored);
}
