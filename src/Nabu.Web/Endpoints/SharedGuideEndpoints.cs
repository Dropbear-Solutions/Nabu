using Microsoft.AspNetCore.Http.HttpResults;
using Nabu.Core.Imaging;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Media;
using Nabu.Web.Accounts;
using Nabu.Web.Security;

namespace Nabu.Web.Endpoints;

/// <summary>
/// SHR-02 and PRV-02: image addresses for the share-link viewer. Like the signed-in viewer's (ADR 0014), each request
/// checks the link again (a revoked link stops its images at once) and redirects to a freshly signed <c>/media</c>
/// URL whose audience is the link, never a person. It always leads to the flattened image: blur baked in.
/// </summary>
internal static class SharedGuideEndpoints
{
    public static IEndpointRouteBuilder MapSharedGuideEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/s/{token}/steps/{stepId:guid}/image", StepImageAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.ShareLink)
            .ExcludeFromDescription()
            .WithName("SharedGuideStepImage");
        return app;
    }

    /// <summary>The address of a step's image on the share-link viewer, at one of <see cref="RenditionSizes"/>.</summary>
    public static string StepImagePath(string token, Guid stepId, int size = RenditionSizes.Full) =>
        GuideImageEndpoints.WithSize($"/s/{token}/steps/{stepId}/image", size);

    private static async Task<Results<RedirectHttpResult, NotFound>> StepImageAsync(
        string token,
        Guid stepId,
        int? w,
        HttpContext context,
        GuideSharingService sharing,
        GuideReaders readers,
        GuideMediaService media,
        Guides.ShareLinkUnlocks unlocks,
        CancellationToken cancellationToken)
    {
        // The redirect itself is never cached: the link is checked again next time.
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        var link = await sharing.ResolveAsync(token, context.User.FindUserId(), unlocks.For(context), cancellationToken);
        if (link is not { Status: ShareLinkStatus.Open, Guide: { } guide })
        {
            return TypedResults.NotFound();
        }

        // COL-04: a link is for readers: in a folder that requires approvals, it shows the published version.
        var step = await readers.StepAsync(guide, stepId, seesDraft: false, cancellationToken);
        var image = step is null ? null : await media.RenditionAsync(step, RenditionSizes.Parse(w), MediaAudience.ForLink(link.LinkId), cancellationToken);
        return image is null ? TypedResults.NotFound() : TypedResults.Redirect(image.Url);
    }
}
