using System.Globalization;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Media;
using Nabu.Web.Accounts;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SEC-15: images are only served through signed, short-lived URLs. Workspace logos and profile pictures need only
/// the signature. Guide content also needs an audience and the guide it is shown in (ADR 0027); that audience must
/// still have access to the guide and the blob must still be one of its current images (PRV-02: originals only for
/// editors). Every refusal is a 404.
/// </summary>
internal static class MediaEndpoints
{
    /// <summary>Folders whose blobs are served to anyone holding a valid signed URL.</summary>
    private static readonly string[] SignatureOnlyFolders = ["logos/", "avatars/"];

    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(MediaUrlSigner.RoutePrefix + "{**key}", async (
                string key,
                long? exp,
                string? aud,
                string? ctx,
                string? sig,
                MediaUrlSigner signer,
                IBlobStore blobs,
                GuideMediaAuthorizer guides,
                TimeProvider time,
                HttpContext context,
                CancellationToken cancellationToken) =>
            {
                MediaAudience? audience = null;
                if (aud is not null)
                {
                    if (!MediaAudience.TryParse(aud, out var parsed))
                    {
                        return Results.NotFound();
                    }

                    audience = parsed;
                }

                MediaContext? item = null;
                if (ctx is not null)
                {
                    if (!MediaContext.TryParse(ctx, out var parsed))
                    {
                        return Results.NotFound();
                    }

                    item = parsed;
                }

                if (exp is not { } expires || !signer.IsValid(key, expires, audience, item, sig))
                {
                    return Results.NotFound();
                }

                var allowed = GuideMediaAuthorizer.IsGuideContent(key)
                    ? audience is { } a && item is { } c && await guides.CanServeAsync(key, a, c, context.User.FindUserId(), cancellationToken)
                    : SignatureOnlyFolders.Any(f => key.StartsWith(f, StringComparison.Ordinal));
                if (!allowed)
                {
                    return Results.NotFound();
                }

                var stream = await blobs.OpenReadAsync(key, cancellationToken);
                if (stream is null)
                {
                    return Results.NotFound();
                }

                var remaining = Math.Max(0, expires - time.GetUtcNow().ToUnixTimeSeconds());
                context.Response.Headers.CacheControl = string.Create(CultureInfo.InvariantCulture, $"private, max-age={remaining}");
                context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
                return Results.Stream(stream, BlobKeys.GetContentType(key));
            })
            .AllowAnonymous()
            .ExcludeFromDescription();
        return app;
    }
}
