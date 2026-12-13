using System.Globalization;
using Nabu.Core.Pages;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Pages;
using Nabu.Web.Accounts;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SEC-15: images are only served through signed, short-lived URLs. Workspace logos and profile pictures need only
/// the signature. Guide content also needs an audience and the guide it is shown in (ADR 0027); that audience must
/// still have access to the guide and the blob must still be one of its current images (PRV-02: originals only for
/// editors). Every refusal is a 404. PAG-02 (ADR 0080): so do the files of pages, which name the page they are shown
/// on and are checked by <see cref="PageMediaAuthorizer"/>.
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
                PageMediaAuthorizer pages,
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

                // PAG-02 (ADR 0080): a page's files name the page, and are checked against it.
                PageMediaFile? pageFile = null;
                bool allowed;
                if (item is { Kind: MediaContextKind.Page } pageItem)
                {
                    pageFile = audience is { } a ? await pages.FindAsync(key, a, pageItem, context.User.FindUserId(), cancellationToken) : null;
                    allowed = pageFile is not null;
                }
                else
                {
                    allowed = GuideMediaAuthorizer.IsGuideContent(key)
                        ? audience is { } a && item is { } c && await guides.CanServeAsync(key, a, c, context.User.FindUserId(), cancellationToken)
                        : SignatureOnlyFolders.Any(f => key.StartsWith(f, StringComparison.Ordinal));
                }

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

                // PAG-02: a page's video plays and seeks; any other file of a page only ever downloads, with its name.
                return pageFile?.Kind switch
                {
                    PageBlockKind.File => Results.Stream(stream, "application/octet-stream", pageFile.FileName ?? "file", enableRangeProcessing: stream.CanSeek),
                    PageBlockKind.Video => Results.Stream(stream, "video/mp4", enableRangeProcessing: stream.CanSeek),
                    _ => Results.Stream(stream, BlobKeys.GetContentType(key)),
                };
            })
            .AllowAnonymous()
            .ExcludeFromDescription();
        return app;
    }
}
