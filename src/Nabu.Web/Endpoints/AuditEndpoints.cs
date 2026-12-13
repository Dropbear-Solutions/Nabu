using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Localization;
using Nabu.Core.Events;
using Nabu.Infrastructure.Audit;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// ADM-04 (ADR 0044): the current workspace's audit log for its Owners and Admins, as JSON a page at a time or as CSV,
/// for a security tool to collect: a token needs the <c>audit:read</c> scope. Times are UTC. The Owners of the server's
/// workspace also get the failed sign-ins that match no account (ADR 0084), as on the page.
/// </summary>
internal static class AuditEndpoints
{
    public static RouteGroupBuilder MapAuditEndpoints(this RouteGroupBuilder api)
    {
        var audit = api.MapGroup("/audit").WithTags("Audit")
            .RequireAuthorization(Policies.WorkspaceAdmin)
            .RequireApiScope(ApiScopes.AuditRead);
        audit.MapGet("", ListAsync)
            .WithName("ListAuditEntries")
            .WithSummary("The workspace's audit log, newest first, a page at a time (pageSize up to 200, 50 by default); before continues from the last ID of a page. Filters: from and to (UTC; to is exclusive), person (a user ID), category (Account, Members, Sharing, Content, Comments, Exports, Privacy or Settings) and action (one event name, such as guide.deleted). An Owner of the server's workspace also gets the failed sign-ins that match no account.");
        audit.MapGet("/csv", CsvAsync)
            .WithName("DownloadAuditLog")
            .WithSummary("The workspace's audit log as CSV, with the same filters, newest first. Each download is itself in the log (audit.exported).");
        return api;
    }

    private static async Task<Results<Ok<AuditPageResponse>, ForbidHttpResult>> ListAsync(
        DateTime? from,
        DateTime? to,
        Guid? person,
        AuditCategory? category,
        string? action,
        long? before,
        int? pageSize,
        CurrentWorkspace current,
        AuditLogService auditLog,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var unmatched = await auditLog.SeesUnmatchedSignInsAsync(session.WorkspaceId, session.Role, cancellationToken);
        var page = await auditLog.ListAsync(Filter(session.WorkspaceId, from, to, person, category, action, unmatched), before, pageSize ?? AuditLogService.DefaultPageSize, cancellationToken);
        return TypedResults.Ok(new AuditPageResponse([.. page.Entries.Select(AuditEntryResponse.From)], page.Older));
    }

    private static async Task<Results<EmptyHttpResult, ForbidHttpResult>> CsvAsync(
        DateTime? from,
        DateTime? to,
        Guid? person,
        AuditCategory? category,
        string? action,
        HttpContext context,
        CurrentWorkspace current,
        AuditLogService auditLog,
        IDomainEvents events,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        await events.PublishAsync(
            new AuditLogExported((category ?? AuditCategory.All).ToString(), Iso(from), Iso(to), Action(action)) { WorkspaceId = session.WorkspaceId, ActorUserId = session.UserId },
            cancellationToken);
        var unmatched = await auditLog.SeesUnmatchedSignInsAsync(session.WorkspaceId, session.Role, cancellationToken);
        var response = context.Response;
        response.ContentType = AuditCsv.ContentType;
        response.Headers.ContentDisposition = $"attachment; filename=\"nabu-audit-{session.Current.Slug}-{DateTime.UtcNow:yyyyMMdd}.csv\"";
        response.Headers.CacheControl = "no-store";
        await using var writer = new StreamWriter(response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await AuditCsv.WriteAsync(writer, auditLog.AllAsync(Filter(session.WorkspaceId, from, to, person, category, action, unmatched), cancellationToken), l, cancellationToken);
        return TypedResults.Empty;
    }

    private static AuditFilter Filter(Guid workspaceId, DateTime? from, DateTime? to, Guid? person, AuditCategory? category, string? action, bool unmatched) =>
        new(workspaceId, Utc(from), Utc(to), person, category ?? AuditCategory.All, Action: Action(action), UnmatchedSignIns: unmatched);

    /// <summary>ADM-04: the action filter, trimmed; none when empty.</summary>
    private static string? Action(string? action) => string.IsNullOrWhiteSpace(action) ? null : action.Trim();

    private static DateTime? Utc(DateTime? value) => value is { } v ? (v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;

    private static string? Iso(DateTime? value) => Utc(value)?.ToString("O", CultureInfo.InvariantCulture);
}

internal sealed record AuditPageResponse(IReadOnlyList<AuditEntryResponse> Entries, long? Older);

internal sealed record AuditEntryResponse(
    long Id,
    DateTime OccurredUtc,
    string Action,
    string Description,
    Guid? ActorUserId,
    string? ActorName,
    string TargetType,
    Guid? TargetId,
    string? TargetName,
    IReadOnlyDictionary<string, string> Details,
    string? ClientIp,
    string? UserAgent)
{
    public static AuditEntryResponse From(AuditLogEntry entry) => new(
        entry.Id,
        DateTime.SpecifyKind(entry.OccurredUtc, DateTimeKind.Utc),
        entry.Action,
        entry.Description,
        entry.ActorUserId,
        entry.ActorName,
        entry.TargetType,
        entry.TargetId,
        entry.TargetName,
        entry.Details,
        entry.ClientIp,
        entry.UserAgent);
}
