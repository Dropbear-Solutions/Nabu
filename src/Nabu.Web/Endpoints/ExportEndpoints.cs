using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Exports;
using Nabu.Web.Guides;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// EXP-01 to EXP-04 and EXP-09: anyone who can view a guide can export it as PDF, Word, HTML, Markdown or the Nabu
/// guide file. An export belongs to the person who asked for it: its status and file answer 404 to everyone else, and
/// to the requester too once they can no longer view the guide (SEC-15). Progress is also pushed over SignalR
/// (ExportHub). Files are downloads, never pages: an HTML export is sent with a sandboxing policy that runs nothing.
/// </summary>
internal static class ExportEndpoints
{
    public static RouteGroupBuilder MapExportEndpoints(this RouteGroupBuilder api)
    {
        var exports = api.MapGroup("/guides/{guideId:guid}/exports").WithTags("Exports").RequireAuthorization(Policies.GuideView).RequireApiScope(ApiScopes.GuidesRead);
        exports.MapPost("", RequestAsync)
            .RequireRateLimiting(RateLimits.Export)
            .WithName("ExportGuide")
            .WithSummary("Starts an export of the guide as Pdf, Word (docx), Html (one file with its images), Markdown (zip) or Native (the Nabu guide file, zip). Answers 202 with its status.");
        exports.MapGet("/{exportId:guid}", GetAsync)
            .WithName("GetExport")
            .WithSummary("The status and progress of an export you asked for.");
        exports.MapGet("/{exportId:guid}/file", DownloadAsync)
            .WithName("DownloadExport")
            .WithSummary("Downloads a finished export you asked for. Files are kept for a day.");
        return api;
    }

    /// <summary>The address of an export's status.</summary>
    public static string StatusPath(Guid guideId, Guid exportId) => $"/api/v1/guides/{guideId}/exports/{exportId}";

    /// <summary>The address an export's file is downloaded from.</summary>
    public static string FilePath(Guid guideId, Guid exportId) => StatusPath(guideId, exportId) + "/file";

    private static async Task<Results<Accepted<ExportResponse>, ValidationProblem, ProblemHttpResult>> RequestAsync(
        ExportRequest? request,
        HttpContext context,
        GuideExportService exports,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var result = await exports.RequestAsync(context.GetGuideAccess(), request?.Format, cancellationToken);
        if (result.Export is { } export)
        {
            return TypedResults.Accepted(StatusPath(export.GuideId, export.Id), ExportResponse.From(export, l));
        }

        return result.TooManyPending
            ? TypedResults.Problem(title: result.Error, statusCode: StatusCodes.Status429TooManyRequests)
            : TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["format"] = [result.Error!] }, title: result.Error);
    }

    private static async Task<Results<Ok<ExportResponse>, NotFound>> GetAsync(
        Guid exportId,
        HttpContext context,
        GuideExportService exports,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        context.Response.Headers.CacheControl = "no-store";
        var export = await exports.FindAsync(access.Guide.Id, exportId, access.UserId, cancellationToken);
        return export is null ? TypedResults.NotFound() : TypedResults.Ok(ExportResponse.From(export, l));
    }

    private static async Task<Results<FileStreamHttpResult, NotFound>> DownloadAsync(
        Guid exportId,
        HttpContext context,
        GuideExportService exports,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var file = await exports.OpenAsync(access.Guide.Id, exportId, access.UserId, cancellationToken);
        if (file is not { } found)
        {
            return TypedResults.NotFound();
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return TypedResults.File(found.Content, ExportFileNames.ContentType(found.Export.Format), found.Export.FileName);
    }
}

internal sealed record ExportRequest(ExportFormat? Format);

/// <summary>An export as the API and the progress hub describe it. <see cref="DownloadUrl"/> is set once it has succeeded.</summary>
internal sealed record ExportResponse(
    Guid Id,
    Guid GuideId,
    ExportFormat Format,
    ExportStatus Status,
    int Progress,
    string? FileName,
    string? DownloadUrl,
    string? FailureReason,
    DateTime CreatedUtc,
    DateTime? ExpiresUtc)
{
    /// <summary>The export as a client receives it; <paramref name="l"/> translates the stored failure reason (L10N-01).</summary>
    public static ExportResponse From(ExportFile export, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(export);
        var done = export.Status == ExportStatus.Succeeded;
        return new ExportResponse(
            export.Id,
            export.GuideId,
            export.Format,
            export.Status,
            export.Progress,
            done ? export.FileName : null,
            done ? ExportEndpoints.FilePath(export.GuideId, export.Id) : null,
            export.Status == ExportStatus.Failed ? l.Translate(export.FailureReason) : null,
            DateTime.SpecifyKind(export.CreatedUtc, DateTimeKind.Utc),
            export.ExpiresUtc is { } expires ? DateTime.SpecifyKind(expires, DateTimeKind.Utc) : null);
    }
}
