using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// EDT-12 (ADR 0057): a guide's versions, for the people who can edit it (404 for a guide the caller cannot see, 403
/// for a viewer, SEC-15): the list, saving and naming one, comparing two (or one with the guide as it is now) and
/// restoring one.
/// </summary>
internal static class VersionEndpoints
{
    /// <summary>The width of the screenshots a comparison links to.</summary>
    public const int CompareImageSize = 800;

    public static RouteGroupBuilder MapVersionEndpoints(this RouteGroupBuilder api)
    {
        var versions = api.MapGroup("/guides/{guideId:guid}/versions").WithTags("Versions").RequireAuthorization(Policies.GuideEdit);
        versions.MapGet("/", ListAsync)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("ListGuideVersions")
            .WithSummary("The guide's versions, newest first: automatic ones (made after 10 quiet minutes of editing), named ones, those made when it was published, and those made around a restore (EDT-12).");
        versions.MapPost("/", SaveAsync)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("SaveGuideVersion")
            .WithSummary("Keeps the guide as it is now as a version, with a name or without one; versions kept this way are never thinned out.");
        versions.MapPatch("/{number:int}", RenameAsync)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("RenameGuideVersion")
            .WithSummary("Names a version, or renames it. An automatic version that gets a name is kept for good.");
        versions.MapGet("/{number:int}/diff", CompareAsync)
            .RequireApiScope(ApiScopes.GuidesRead)
            .WithName("CompareGuideVersions")
            .WithSummary("Compares a version with version `with`, or with the guide as it is now when `with` is left out: the title, description and every row (added, removed, moved, changed), texts word by word, and links to the screenshots that changed.");
        versions.MapPost("/{number:int}/restore", RestoreAsync)
            .RequireApiScope(ApiScopes.GuidesWrite)
            .WithName("RestoreGuideVersion")
            .WithSummary("Makes the guide as the version was. The guide as it was is kept as a version first, and the restore makes a new version; blurs flattened since stay flattened.");
        return api;
    }

    private static async Task<Ok<IReadOnlyList<VersionResponse>>> ListAsync(HttpContext context, VersionService versions, CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var list = await versions.ListAsync(access.Guide.Id, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<VersionResponse>>([.. list.Select(ToResponse)]);
    }

    private static async Task<Results<Created<VersionResponse>, ValidationProblem>> SaveAsync(
        SaveVersionRequest request,
        HttpContext context,
        VersionService versions,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        // EDT-12: the name is optional when saving; a version saved without one is still kept for good.
        if (Validate(request.Name, l, required: false) is { } invalid)
        {
            return invalid;
        }

        var access = context.GetGuideAccess();
        var version = await versions.SaveNamedAsync(access, request.Name, cancellationToken);
        if (version is null)
        {
            return Invalid(l["The guide could not be saved as a version."], "name");
        }

        var saved = (await versions.ListAsync(access.Guide.Id, cancellationToken)).First(v => v.Number == version.Number);
        return TypedResults.Created($"/api/v1/guides/{access.Guide.Id}/versions/{version.Number}", ToResponse(saved));
    }

    private static async Task<Results<NoContent, ValidationProblem, NotFound>> RenameAsync(
        int number,
        SaveVersionRequest request,
        HttpContext context,
        VersionService versions,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (Validate(request.Name, l) is { } invalid)
        {
            return invalid;
        }

        var access = context.GetGuideAccess();
        return await versions.RenameAsync(access.Guide.Id, number, request.Name!, cancellationToken) ? TypedResults.NoContent() : TypedResults.NotFound();
    }

    private static async Task<Results<Ok<VersionDiffResponse>, NotFound>> CompareAsync(
        int number,
        int? with,
        HttpContext context,
        VersionService versions,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var diff = await versions.CompareAsync(access.Guide.Id, number, with, cancellationToken);
        if (diff is null)
        {
            return TypedResults.NotFound();
        }

        var guideId = access.Guide.Id;
        string? Image(int? version, Guid rowId) => version is { } n
            ? GuideImageEndpoints.VersionImagePath(guideId, n, rowId, CompareImageSize)
            : GuideImageEndpoints.StepImagePath(guideId, rowId, CompareImageSize);
        var rows = diff.Rows.Select(r =>
        {
            // Screenshots are linked only where they matter to the comparison: those that changed, came or went.
            var shown = r.ImageChanged || r.LayersChanged || r.Change is RowChange.Added or RowChange.Removed;
            return new RowDiffResponse(
                r.Id,
                r.Change,
                r.Kind,
                r.BeforeNumber,
                r.AfterNumber,
                r.Text.Spans,
                r.FormattingChanged,
                r.ImageChanged,
                r.LayersChanged,
                shown && r.HasBeforeImage ? Image(number, r.Id) : null,
                shown && r.HasAfterImage ? Image(with, r.Id) : null,
                r.BeforeStyle,
                r.AfterStyle);
        });
        return TypedResults.Ok(new VersionDiffResponse(number, with, diff.Changed, diff.Title.Spans, diff.Description.Spans, [.. rows]));
    }

    private static async Task<Results<Ok<RestoreVersionResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> RestoreAsync(
        int number,
        HttpContext context,
        VersionService versions,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var result = await versions.RestoreAsync(access, number, cancellationToken);
        return result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Ok(new RestoreVersionResponse(number, result.BeforeNumber, result.RestoredNumber, result.KeptImages)),
            StepOutcome.NotFound => TypedResults.NotFound(),
            StepOutcome.Conflict => TypedResults.Conflict(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = l["Someone else changed this in the meantime."],
                Detail = result.Error,
            }),
            _ => Invalid(result.Error!),
        };
    }

    /// <summary>A version's name: needed to name a version, optional when saving one.</summary>
    internal static ValidationProblem? Validate(string? name, IStringLocalizer l, bool required = true)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return required ? Invalid(l["Enter a name for the version."], "name") : null;
        }

        return name.Length > GuideVersion.NameMaxLength * 2 ? Invalid(l["The name is too long."], "name") : null;
    }

    private static VersionResponse ToResponse(VersionSummary v) =>
        new(v.Number, v.Kind, v.Name, v.AuthorId, v.AuthorName, v.CreatedUtc, v.Title, v.StepCount, v.RestoredNumber);

    private static ValidationProblem Invalid(string error, string field = "") =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);
}

/// <summary>
/// EDT-12: a version's name (one line; longer names are cut to 200 characters). Optional when saving a version, needed
/// when naming one.
/// </summary>
internal sealed record SaveVersionRequest(string? Name);

internal sealed record VersionResponse(
    int Number,
    GuideVersionKind Kind,
    string? Name,
    Guid? AuthorId,
    string? AuthorName,
    DateTime CreatedUtc,
    string Title,
    int StepCount,
    int? RestoredNumber);

/// <summary>
/// EDT-12: version <see cref="Number"/> compared with version <see cref="With"/> (or the guide now, when null). Texts
/// are runs of words that stayed (<c>Same</c>), went (<c>Removed</c>) or came (<c>Added</c>).
/// </summary>
internal sealed record VersionDiffResponse(
    int Number,
    int? With,
    bool Changed,
    IReadOnlyList<DiffSpan> Title,
    IReadOnlyList<DiffSpan> Description,
    IReadOnlyList<RowDiffResponse> Rows);

/// <summary>
/// One row of a comparison, in the newer order (rows that went are where they were). The screenshot links go to the
/// image as it was and as it is, at <see cref="VersionEndpoints.CompareImageSize"/> pixels wide; one that cannot be
/// shown any more (blurs were flattened into it since) answers 404.
/// </summary>
internal sealed record RowDiffResponse(
    Guid Id,
    RowChange Change,
    StepKind Kind,
    int? BeforeNumber,
    int? AfterNumber,
    IReadOnlyList<DiffSpan> Text,
    bool FormattingChanged,
    bool ImageChanged,
    bool LayersChanged,
    string? BeforeImage,
    string? AfterImage,
    CalloutStyle? BeforeStyle,
    CalloutStyle? AfterStyle);

/// <summary>
/// EDT-12: the version restored, the version that keeps the guide as it was (null when the latest already did), the
/// version the restore made, and how many steps kept their screenshot because the version's could not come back.
/// </summary>
internal sealed record RestoreVersionResponse(int Number, int? BeforeNumber, int? RestoredNumber, int KeptImages);
