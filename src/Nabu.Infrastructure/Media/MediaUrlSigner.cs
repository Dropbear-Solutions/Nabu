using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Security;

namespace Nabu.Infrastructure.Media;

/// <summary>
/// SEC-15: images are only reachable through <c>/media/{key}?exp=…&amp;aud=…&amp;ctx=…&amp;sig=…</c>. The signature
/// is HMAC-SHA256 over the key, the expiry, the audience and the item context, with a server key kept under Data
/// Protection. URLs live for 15 minutes; the expiry is rounded up to five minutes so that the browser cache can reuse
/// a URL across page loads. Guide images always carry an audience (<see cref="MediaAudience"/>) and the guide they
/// are shown in (<see cref="MediaContext"/>, ADR 0027); workspace logos and avatars carry neither.
/// </summary>
public sealed class MediaUrlSigner(TimeProvider time)
{
    public const string RoutePrefix = "/media/";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private const string SecretName = "media-url-signing-key";
    private static readonly long GranularitySeconds = (long)TimeSpan.FromMinutes(5).TotalSeconds;

    private byte[]? _key;

    /// <summary>Loads (or creates) the signing key. Called once at start-up.</summary>
    public async Task InitializeAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        _key = await scope.ServiceProvider.GetRequiredService<AppSecretStore>().GetOrCreateAsync(SecretName, 32, cancellationToken);
    }

    /// <summary>Test hook: use a known key.</summary>
    internal void UseKey(byte[] key) => _key = key;

    /// <summary>Returns an application-relative signed URL for a blob that needs only the signature (logos, avatars).</summary>
    public string CreateUrl(string blobKey) => CreateUrl(blobKey, null, null);

    /// <summary>Returns an application-relative signed URL for guide content, bound to its audience and its guide.</summary>
    public string CreateUrl(string blobKey, MediaAudience audience, MediaContext context) => CreateUrl(blobKey, (MediaAudience?)audience, context);

    private string CreateUrl(string blobKey, MediaAudience? audience, MediaContext? context)
    {
        BlobKeys.EnsureValid(blobKey);
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var expires = (now + (long)Lifetime.TotalSeconds + GranularitySeconds - 1) / GranularitySeconds * GranularitySeconds;
        var signature = Base64Url.EncodeToString(Sign(blobKey, expires, audience, context));
        var url = new StringBuilder(RoutePrefix).Append(blobKey).Append(CultureInfo.InvariantCulture, $"?exp={expires}");
        if (audience is { } a)
        {
            url.Append(CultureInfo.InvariantCulture, $"&aud={a}");
        }

        if (context is { } c)
        {
            url.Append(CultureInfo.InvariantCulture, $"&ctx={c}");
        }

        return url.Append("&sig=").Append(signature).ToString();
    }

    /// <summary>True when the signature (issued without an audience or context) matches and the URL has not expired.</summary>
    public bool IsValid(string blobKey, long expires, string? signature) => IsValid(blobKey, expires, null, null, signature);

    /// <summary>True when the signature matches the key, expiry, audience and context, and the URL has not expired.</summary>
    public bool IsValid(string blobKey, long expires, MediaAudience? audience, MediaContext? context, string? signature)
    {
        if (!BlobKeys.IsValid(blobKey) || string.IsNullOrEmpty(signature) || signature.Length > 64)
        {
            return false;
        }

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        if (expires < now || expires > now + (long)Lifetime.TotalSeconds + GranularitySeconds)
        {
            return false;
        }

        // TryDecodeFromChars throws on malformed input, so check the alphabet first.
        Span<byte> provided = stackalloc byte[48];
        if (!Base64Url.IsValid(signature) || !Base64Url.TryDecodeFromChars(signature, provided, out var written) || written != 32)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(provided[..written], Sign(blobKey, expires, audience, context));
    }

    private byte[] Sign(string blobKey, long expires, MediaAudience? audience, MediaContext? context)
    {
        var key = _key ?? throw new InvalidOperationException("The media signing key has not been loaded.");

        // Without a context the message is the one v0.1 signed, so logo and avatar URLs issued before an upgrade still work.
        var text = context is { } c
            ? string.Create(CultureInfo.InvariantCulture, $"{blobKey}\n{expires}\n{audience}\n{c}")
            : string.Create(CultureInfo.InvariantCulture, $"{blobKey}\n{expires}\n{audience}");
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));
    }
}
