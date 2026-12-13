using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Core.Events;
using Nabu.Infrastructure.Audit;
using Nabu.Web.Accounts;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// ADM-04 (ADR 0044): the workspace's audit log, for its Owners and Admins (the /Workspace folder policy), at
/// <c>/w/{slug}/audit</c>: newest first, filtered by dates (in the reader's time zone), person, kind of event and one
/// action, and downloaded as CSV with the same filter. Each download is audited. The Owners of the server's workspace
/// also read the failed sign-ins that match no account (ADR 0084).
/// </summary>
public sealed class AuditModel(CurrentWorkspace current, AuditLogService auditLog, IDomainEvents events, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public DateOnly? From { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateOnly? To { get; set; }

    [BindProperty(SupportsGet = true)]
    public Guid? Person { get; set; }

    [BindProperty(SupportsGet = true)]
    public AuditCategory Category { get; set; }

    /// <summary>ADM-04: one action (an event name such as <c>guide.deleted</c>), or every action.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Action { get; set; }

    /// <summary>The actions to choose from, by category.</summary>
    public IReadOnlyList<AuditActionChoice> Actions { get; private set; } = [];

    [BindProperty(SupportsGet = true)]
    public long? Before { get; set; }

    public WorkspaceSession Session { get; private set; } = null!;

    public AuditLogPage Log { get; private set; } = new([], null);

    public IReadOnlyList<AuditPerson> People { get; private set; } = [];

    /// <summary>ADM-04 (ADR 0084): the reader also sees the failed sign-ins on the server that match no account.</summary>
    public bool ShowsUnmatchedSignIns { get; private set; }

    /// <summary>A date range that ends before it starts, which shows nothing.</summary>
    public bool RangeIsBackwards => From is { } from && To is { } to && to < from;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        Session = session;
        People = await auditLog.PeopleAsync(session.WorkspaceId, cancellationToken);
        Actions = auditLog.ActionChoices();
        ShowsUnmatchedSignIns = await auditLog.SeesUnmatchedSignInsAsync(session.WorkspaceId, session.Role, cancellationToken);
        if (!RangeIsBackwards)
        {
            Log = await auditLog.ListAsync(Filter(session.WorkspaceId), Before, AuditLogService.DefaultPageSize, cancellationToken);
        }

        return Page();
    }

    /// <summary>The log with the page's filter as CSV, streamed as it is read.</summary>
    public async Task<IActionResult> OnGetCsvAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        await events.PublishAsync(
            new AuditLogExported(Category.ToString(), From?.ToString("O", CultureInfo.InvariantCulture), To?.ToString("O", CultureInfo.InvariantCulture), ChosenAction) { WorkspaceId = session.WorkspaceId, ActorUserId = session.UserId },
            cancellationToken);
        var name = $"nabu-audit-{session.Current.Slug}-{DateTime.UtcNow:yyyyMMdd}.csv";
        Response.ContentType = AuditCsv.ContentType;
        Response.Headers.ContentDisposition = $"attachment; filename=\"{name}\"";
        Response.Headers.CacheControl = "no-store";
        ShowsUnmatchedSignIns = await auditLog.SeesUnmatchedSignInsAsync(session.WorkspaceId, session.Role, cancellationToken);
        await using var writer = new StreamWriter(Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var entries = RangeIsBackwards ? Empty() : auditLog.AllAsync(Filter(session.WorkspaceId), cancellationToken);
        await AuditCsv.WriteAsync(writer, entries, l, cancellationToken);
        return new EmptyResult();
    }

    /// <summary>The page's filter: whole days in the reader's time zone, the end day included.</summary>
    private AuditFilter Filter(Guid workspaceId) => new(
        workspaceId,
        From is { } from ? User.StartOfUserDayUtc(from) : null,
        To is { } to ? User.StartOfUserDayUtc(to.AddDays(1)) : null,
        Person,
        Category,
        Action: ChosenAction,
        UnmatchedSignIns: ShowsUnmatchedSignIns);

    /// <summary>The action filter, trimmed; none when empty.</summary>
    private string? ChosenAction => string.IsNullOrWhiteSpace(Action) ? null : Action.Trim();

    /// <summary>The query string of the current filter, for links that keep it.</summary>
    public Dictionary<string, string> RouteValues(long? before = null)
    {
        var values = new Dictionary<string, string>();
        if (From is { } from)
        {
            values["from"] = from.ToString("O", CultureInfo.InvariantCulture);
        }

        if (To is { } to)
        {
            values["to"] = to.ToString("O", CultureInfo.InvariantCulture);
        }

        if (Person is { } person)
        {
            values["person"] = person.ToString();
        }

        if (Category != AuditCategory.All)
        {
            values["category"] = Category.ToString();
        }

        if (ChosenAction is { } action)
        {
            values["action"] = action;
        }

        if (before is { } older)
        {
            values["before"] = older.ToString(CultureInfo.InvariantCulture);
        }

        return values;
    }

    private static async IAsyncEnumerable<AuditLogEntry> Empty()
    {
        await Task.CompletedTask;
        yield break;
    }
}
