using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Web.Localization;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// LIB-09 (ADR 0032): bulk actions on guides of the current workspace: move, tag, delete, share, unshare and export,
/// and giving or removing access on guides, pages and folders.
/// The work is done by a job, which checks each guide's permission when it reaches it; progress is also pushed over
/// SignalR (<see cref="Guides.BulkActionHub"/>). A bulk action belongs to the person who started it: every route with a
/// <c>{bulkActionId}</c> answers 404 to everyone else (BulkActionIdorTests).
/// </summary>
internal static class BulkActionEndpoints
{
    public static RouteGroupBuilder MapBulkActionEndpoints(this RouteGroupBuilder api)
    {
        // SEC-08 (ADR 0037): every bulk action reads guides; starting one needs more for what it does (StartAsync).
        var bulk = api.MapGroup("/bulk-actions").WithTags("Bulk actions").RequireAuthorization(Policies.WorkspaceMember).RequireApiScope(ApiScopes.GuidesRead);
        bulk.MapPost("", StartAsync)
            .RequireRateLimiting(RateLimits.BulkAction)
            .WithName("StartBulkAction")
            .WithSummary("Starts a bulk action on up to 500 guides, pages and folders (guideIds, pageIds, folderIds): Move (folderId), Tag (tag), Delete, Share (userId, permission), Unshare (userId), Export (format; pages as PDF, Word, HTML or Markdown, not as the Nabu guide file), GiveAccess (userId or teamId, and level: View, Comment, Edit or Manage) or RemoveAccess (userId or teamId). Folders take part only in GiveAccess and RemoveAccess. Each item is checked when the job reaches it: changing access needs Manage on it. Answers 202 with its status; 429 while another of yours is waiting or running. With a token, Move, Tag and Delete also need the guides:write scope for guides and pages:write for pages; Share, Unshare, GiveAccess and RemoveAccess the sharing scope.");
        bulk.MapGet("", ListAsync)
            .WithName("ListBulkActions")
            .WithSummary("Your bulk actions in the current workspace from the last day, newest first, without their reports.");
        bulk.MapGet("/{bulkActionId:guid}", GetAsync)
            .WithName("GetBulkAction")
            .WithSummary("The status of a bulk action you started, with every guide it skipped so far and why.");
        bulk.MapGet("/{bulkActionId:guid}/file", DownloadAsync)
            .WithName("DownloadBulkExport")
            .WithSummary("Downloads the zip of a finished bulk export you started, while you can still open every guide in it. Kept for a day.");
        return api;
    }

    /// <summary>The address of a bulk action's status.</summary>
    public static string StatusPath(Guid bulkActionId) => $"/api/v1/bulk-actions/{bulkActionId}";

    /// <summary>The address a bulk export's zip is downloaded from.</summary>
    public static string FilePath(Guid bulkActionId) => StatusPath(bulkActionId) + "/file";

    private static async Task<Results<Accepted<BulkActionResponse>, ValidationProblem, ProblemHttpResult, ForbidHttpResult>> StartAsync(
        StartBulkActionRequest? request,
        HttpContext context,
        CurrentWorkspace current,
        BulkActionService bulk,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        // SEC-08 (ADR 0037): exporting only reads; moving, tagging and deleting change guides (guides:write) and pages
        // (pages:write, ADR 0074); sharing and changing access (LIB-09) need "sharing". ADR 0084: exporting pages reads
        // them, so it needs pages:read, now that guides:read no longer reaches pages.
        var changes = request?.Action is BulkActionKind.Move or BulkActionKind.Tag or BulkActionKind.Delete;
        string?[] needed =
        [
            changes && request?.GuideIds is { Count: > 0 } ? ApiScopes.GuidesWrite : null,
            changes && request?.PageIds is { Count: > 0 } ? ApiScopes.PagesWrite : null,
            request?.Action is BulkActionKind.Export && request.PageIds is { Count: > 0 } ? ApiScopes.PagesRead : null,
            request?.Action is BulkActionKind.Share or BulkActionKind.Unshare or BulkActionKind.GiveAccess or BulkActionKind.RemoveAccess ? ApiScopes.Sharing : null,
        ];
        foreach (var scope in needed.OfType<string>())
        {
            if (ApiScopeEndpointExtensions.InsufficientScope(context, scope, l) is { } refused)
            {
                return refused;
            }
        }

        var result = await bulk.RequestAsync(
            session.WorkspaceId,
            session.UserId,
            session.Role,
            new BulkActionRequest(request?.Action, request?.GuideIds, request?.FolderId, request?.Tag, request?.UserId, request?.Permission, request?.Format, request?.PageIds, request?.TeamId, request?.Level, request?.FolderIds),
            cancellationToken);
        if (result.Action is { } action)
        {
            return TypedResults.Accepted(StatusPath(action.Id), BulkActionResponse.From(action, l, downloadable: false, skipped: []));
        }

        return result.AlreadyRunning
            ? TypedResults.Problem(title: result.Error, statusCode: StatusCodes.Status429TooManyRequests)
            : TypedResults.ValidationProblem(new Dictionary<string, string[]> { [result.Field ?? string.Empty] = [result.Error!] }, title: result.Error);
    }

    private static async Task<Results<Ok<IReadOnlyList<BulkActionResponse>>, ForbidHttpResult>> ListAsync(
        HttpContext context,
        CurrentWorkspace current,
        BulkActionService bulk,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        context.Response.Headers.CacheControl = "no-store";
        var actions = await bulk.ListAsync(session.WorkspaceId, session.UserId, cancellationToken);
        var list = new List<BulkActionResponse>(actions.Count);
        foreach (var action in actions)
        {
            list.Add(BulkActionResponse.From(action, l, await bulk.CanDownloadAsync(action, cancellationToken)));
        }

        return TypedResults.Ok<IReadOnlyList<BulkActionResponse>>(list);
    }

    private static async Task<Results<Ok<BulkActionResponse>, NotFound, ForbidHttpResult>> GetAsync(
        Guid bulkActionId,
        HttpContext context,
        CurrentWorkspace current,
        BulkActionService bulk,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        context.Response.Headers.CacheControl = "no-store";
        var action = await bulk.FindAsync(session.WorkspaceId, session.UserId, bulkActionId, cancellationToken);
        if (action is null)
        {
            return TypedResults.NotFound();
        }

        var skipped = await bulk.SkippedAsync(action, cancellationToken);
        return TypedResults.Ok(BulkActionResponse.From(action, l, await bulk.CanDownloadAsync(action, cancellationToken), skipped));
    }

    private static async Task<Results<FileStreamHttpResult, NotFound, ForbidHttpResult>> DownloadAsync(
        Guid bulkActionId,
        HttpContext context,
        CurrentWorkspace current,
        BulkActionService bulk,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        var file = await bulk.OpenFileAsync(session.WorkspaceId, session.UserId, bulkActionId, cancellationToken);
        if (file is not { } found)
        {
            return TypedResults.NotFound();
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return TypedResults.File(found.Content, "application/zip", found.Action.FileName);
    }
}

/// <summary>
/// What to do with which guides and pages (ADR 0074). <see cref="GuideIds"/> are done in this order, each once, then
/// <see cref="PageIds"/> (pages are moved, tagged, deleted, shared and unshared as guides are), then
/// <see cref="FolderIds"/> (only to give or remove access). Move needs <see cref="FolderId"/>; Tag needs
/// <see cref="Tag"/>; Share needs <see cref="UserId"/> and <see cref="Permission"/>; Unshare needs <see cref="UserId"/>;
/// Export needs <see cref="Format"/>; GiveAccess needs <see cref="UserId"/> or <see cref="TeamId"/>, and
/// <see cref="Level"/>; RemoveAccess needs <see cref="UserId"/> or <see cref="TeamId"/>.
/// </summary>
internal sealed record StartBulkActionRequest(
    BulkActionKind? Action,
    IReadOnlyList<Guid>? GuideIds,
    Guid? FolderId,
    string? Tag,
    Guid? UserId,
    SharePermission? Permission,
    ExportFormat? Format,
    IReadOnlyList<Guid>? PageIds = null,
    Guid? TeamId = null,
    AccessLevel? Level = null,
    IReadOnlyList<Guid>? FolderIds = null);

/// <summary>
/// A bulk action as the API and the progress hub describe it. <see cref="Processed"/> guides of <see cref="Total"/> have
/// been <see cref="Done"/> or <see cref="Skipped"/>. <see cref="SkippedGuides"/> is the report (status only; null in hub
/// messages and lists). <see cref="DownloadUrl"/> is set once an export's zip can be downloaded.
/// </summary>
internal sealed record BulkActionResponse(
    Guid Id,
    BulkActionKind Action,
    BulkActionStatus Status,
    int Total,
    int Processed,
    int Done,
    int Skipped,
    Guid? FolderId,
    string? Tag,
    Guid? UserId,
    Guid? TeamId,
    SharePermission? Permission,
    AccessLevel? Level,
    ExportFormat? Format,
    string? FailureReason,
    string? FileName,
    string? DownloadUrl,
    DateTime CreatedUtc,
    DateTime? CompletedUtc,
    DateTime? ExpiresUtc,
    IReadOnlyList<SkippedGuideResponse>? SkippedGuides)
{
    /// <summary>The bulk action as a client receives it; <paramref name="l"/> translates the stored failure reason (L10N-01).</summary>
    public static BulkActionResponse From(BulkAction action, IStringLocalizer l, bool downloadable, IReadOnlyList<SkippedGuide>? skipped = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        return new BulkActionResponse(
            action.Id,
            action.Action,
            action.Status,
            action.Total,
            action.Position,
            action.Done,
            action.Skipped,
            action.FolderId,
            action.TagName,
            action.TargetUserId,
            action.TargetTeamId,
            action.Permission,
            action.Level,
            action.Format,
            action.Status == BulkActionStatus.Failed ? l.Translate(action.FailureReason) : null,
            downloadable ? action.FileName : null,
            downloadable ? BulkActionEndpoints.FilePath(action.Id) : null,
            DateTime.SpecifyKind(action.CreatedUtc, DateTimeKind.Utc),
            action.CompletedUtc is { } completed ? DateTime.SpecifyKind(completed, DateTimeKind.Utc) : null,
            action.ExpiresUtc is { } expires ? DateTime.SpecifyKind(expires, DateTimeKind.Utc) : null,
            skipped is null ? null : [.. skipped.Select(s => new SkippedGuideResponse(s.GuideId, s.Title, s.Reason) { Type = s.Type })]);
    }
}

/// <summary>A guide the bulk action skipped: its title only while you can still see it, and why, in your language.</summary>
internal sealed record SkippedGuideResponse(Guid GuideId, string? Title, string Reason)
{
    /// <summary>ADR 0074: Guide, or Page or Folder when <see cref="GuideId"/> is a page's or a folder's ID.</summary>
    public Nabu.Core.Permissions.ItemType Type { get; init; } = Nabu.Core.Permissions.ItemType.Guide;
}
