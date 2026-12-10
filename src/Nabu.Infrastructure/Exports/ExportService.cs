using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;

namespace Nabu.Infrastructure.Exports;

/// <summary>Tells the person who asked for an export how it is getting on (the web app pushes it over SignalR).</summary>
public interface IExportNotifier
{
    Task ExportChangedAsync(ExportFile export, CancellationToken cancellationToken);
}

internal sealed class NullExportNotifier : IExportNotifier
{
    public Task ExportChangedAsync(ExportFile export, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The outcome of asking for an export: the queued export, or why it was refused.</summary>
public sealed record ExportRequestResult(ExportFile? Export, string? Error, bool TooManyPending = false);

/// <summary>
/// EXP-01 to EXP-04 and EXP-09: anyone who can view a guide can export it. The export is built by a job; it belongs to
/// the person who asked for it, who alone can see its progress and download it, for a day (ADR 0017). ADR 0074: the
/// same for pages, as PDF, Word, HTML or Markdown; the Nabu guide file holds one guide, and a page is not one.
/// </summary>
public sealed class ExportService(NabuDbContext db, IPermissionService permissions, IJobQueue jobs, IBlobStore blobs, IDomainEvents events, IOptions<ExportOptions> options, TimeProvider time, IStringLocalizer l)
{
    public const string ChooseFormat = "Choose PDF, Word, HTML, Markdown or Nabu guide file.";

    public const string ChoosePageFormat = "Choose PDF, Word, HTML or Markdown.";

    /// <summary>
    /// ADR 0074: the formats a page is exported in: the documents people read, and (EXP-02, amended 2026-12-10)
    /// Markdown, as the guides' Markdown. Not the Nabu guide file, whose format is one guide's.
    /// </summary>
    public static bool PagesExportAs(ExportFormat format) => format is ExportFormat.Pdf or ExportFormat.Word or ExportFormat.Html or ExportFormat.Markdown;

    public async Task<ExportRequestResult> RequestAsync(IItemAccess access, ExportFormat? format, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        var page = access.Item.Type == ItemType.Page;
        if (page && (format is not { } asked || !PagesExportAs(asked)))
        {
            return new ExportRequestResult(null, l["Choose PDF, Word, HTML or Markdown."]);
        }

        if (format is not { } chosen || !Enum.IsDefined(chosen))
        {
            return new ExportRequestResult(null, l["Choose PDF, Word, HTML, Markdown or Nabu guide file."]);
        }

        var settings = options.Value;
        if (chosen == ExportFormat.Pdf && !settings.PdfEnabled)
        {
            return new ExportRequestResult(null, l["PDF export is turned off on this server. Export to Word, HTML or Markdown instead."]);
        }

        var pending = await db.ExportFiles.CountAsync(
            e => e.RequestedByUserId == access.UserId && (e.Status == ExportStatus.Queued || e.Status == ExportStatus.Running),
            cancellationToken);
        if (pending >= settings.MaxPendingPerUser)
        {
            return new ExportRequestResult(null, l["You already have {0} exports in progress. Wait for one to finish, then try again.", pending], TooManyPending: true);
        }

        var id = access.Item.Id;
        var export = new ExportFile
        {
            GuideId = page ? null : id,
            PageId = page ? id : null,
            RequestedByUserId = access.UserId,
            Format = chosen,
            Status = ExportStatus.Queued,
            CreatedUtc = time.GetUtcNow().UtcDateTime,
        };
        db.ExportFiles.Add(export);
        jobs.Enqueue(new ExportGuideJob(export.Id), workspaceId: access.WorkspaceId);
        events.Raise(new ExportRequested(page ? null : id, access.Title, export.Id, chosen.ToString(), page ? id : null) { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId });
        await db.SaveChangesAsync(cancellationToken);
        return new ExportRequestResult(export, null);
    }

    /// <summary>An export of the guide or page, if <paramref name="userId"/> asked for it; nobody else ever sees it.</summary>
    public Task<ExportFile?> FindAsync(ItemRef item, Guid exportId, Guid userId, CancellationToken cancellationToken)
    {
        var exports = db.ExportFiles.AsNoTracking().Where(e => e.Id == exportId && e.RequestedByUserId == userId);
        exports = item.Type == ItemType.Page ? exports.Where(e => e.PageId == item.Id) : exports.Where(e => e.GuideId == item.Id);
        return exports.SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The finished file of an export that has not expired, if <paramref name="userId"/> asked for it. The caller has
    /// checked that they can still read the guide or page (SEC-15); for a page, they must also still read every guide
    /// whose steps the file holds (WP-1.1), since losing a guide takes it out of every export as from the page itself.
    /// </summary>
    public async Task<(ExportFile Export, Stream Content)?> OpenAsync(ItemRef item, Guid exportId, Guid userId, CancellationToken cancellationToken)
    {
        var export = await FindAsync(item, exportId, userId, cancellationToken);
        if (export is not { Status: ExportStatus.Succeeded, BlobKey: { } key, ExpiresUtc: { } expires } || expires <= time.GetUtcNow().UtcDateTime)
        {
            return null;
        }

        if (export.EmbeddedGuides is { Count: > 0 } embedded && !await Library.BulkActionService.CanReadAllAsync(permissions, userId, embedded, [], cancellationToken))
        {
            return null;
        }

        var content = await blobs.OpenReadAsync(key, cancellationToken);
        return content is null ? null : (export, content);
    }
}
