using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;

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
/// the person who asked for it, who alone can see its progress and download it, for a day (ADR 0017).
/// </summary>
public sealed class GuideExportService(NabuDbContext db, IJobQueue jobs, IBlobStore blobs, IDomainEvents events, IOptions<ExportOptions> options, TimeProvider time, IStringLocalizer l)
{
    public const string ChooseFormat = "Choose PDF, Word, HTML, Markdown or Nabu guide file.";

    public async Task<ExportRequestResult> RequestAsync(GuideAccess access, ExportFormat? format, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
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

        var export = new ExportFile
        {
            GuideId = access.Guide.Id,
            RequestedByUserId = access.UserId,
            Format = chosen,
            Status = ExportStatus.Queued,
            CreatedUtc = time.GetUtcNow().UtcDateTime,
        };
        db.ExportFiles.Add(export);
        jobs.Enqueue(new ExportGuideJob(export.Id));
        events.Raise(new ExportRequested(access.Guide.Id, access.Guide.Title, export.Id, chosen.ToString()) { WorkspaceId = access.Guide.WorkspaceId, ActorUserId = access.UserId });
        await db.SaveChangesAsync(cancellationToken);
        return new ExportRequestResult(export, null);
    }

    /// <summary>An export of the guide, if <paramref name="userId"/> asked for it; nobody else ever sees it.</summary>
    public Task<ExportFile?> FindAsync(Guid guideId, Guid exportId, Guid userId, CancellationToken cancellationToken) =>
        db.ExportFiles.AsNoTracking()
            .SingleOrDefaultAsync(e => e.Id == exportId && e.GuideId == guideId && e.RequestedByUserId == userId, cancellationToken);

    /// <summary>The finished file of an export that has not expired, if <paramref name="userId"/> asked for it.</summary>
    public async Task<(ExportFile Export, Stream Content)?> OpenAsync(Guid guideId, Guid exportId, Guid userId, CancellationToken cancellationToken)
    {
        var export = await FindAsync(guideId, exportId, userId, cancellationToken);
        if (export is not { Status: ExportStatus.Succeeded, BlobKey: { } key, ExpiresUtc: { } expires } || expires <= time.GetUtcNow().UtcDateTime)
        {
            return null;
        }

        var content = await blobs.OpenReadAsync(key, cancellationToken);
        return content is null ? null : (export, content);
    }
}
