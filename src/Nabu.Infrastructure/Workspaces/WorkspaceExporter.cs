using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nabu.Core.Comments;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Workspaces;

/// <summary>What <see cref="WorkspaceExporter"/> wrote; <see cref="MissingFiles"/> lists stored files that could not be found.</summary>
public sealed record WorkspaceExportResult(string WorkspaceName, int Guides, int Steps, int Comments, int Files, long FileBytes, IReadOnlyList<string> MissingFiles, int Pages = 0);

/// <summary>
/// EXP-08 (ADR 0051): writes a workspace to a workspace file (<see cref="WorkspaceArchive"/>): everything not in the
/// trash, with the screenshots as stored (with their editing layers, not flattened), the originals kept for Owners and
/// Admins, every grant and every comment, and the pages with their blocks and files (ADR 0059). Files are read through
/// the server's store, so they are written decrypted (SEC-10): the file is as sensitive as a backup. Guides and pages
/// are read a batch at a time and written as they are read, so a large workspace never sits in memory whole. Audited
/// (<see cref="WorkspaceExported"/>).
/// </summary>
public sealed partial class WorkspaceExporter(NabuDbContext db, IBlobStore blobs, IDomainEvents events, TimeProvider time, ILogger<WorkspaceExporter> logger)
{
    private const int GuideBatch = 50;

    public async Task<WorkspaceExportResult> ExportAsync(Guid workspaceId, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        var workspace = await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(w => w.Id == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException("There is no such workspace.");

        // Trashing a folder trashes everything below it; a folder under one in the trash is left out all the same.
        var allFolders = await db.Folders.AsNoTracking().Where(f => f.WorkspaceId == workspaceId).ToListAsync(cancellationToken);
        var trashed = allFolders.Where(f => f.DeletedUtc is not null).Select(f => f.Path).ToList();
        var folders = allFolders
            .Where(f => f.DeletedUtc is null && !trashed.Any(p => f.Path.StartsWith(p, StringComparison.Ordinal)))
            .OrderBy(f => Folder.DepthOf(f.Path)).ThenBy(f => f.Path, StringComparer.Ordinal)
            .ToList();
        var folderIds = folders.Select(f => f.Id).ToHashSet();
        var guideIds = (await db.Guides.AsNoTracking()
                .Where(g => g.WorkspaceId == workspaceId && g.DeletedUtc == null)
                .OrderBy(g => g.CreatedUtc).ThenBy(g => g.Id)
                .Select(g => new { g.Id, g.FolderId })
                .ToListAsync(cancellationToken))
            .Where(g => folderIds.Contains(g.FolderId))
            .Select(g => g.Id)
            .ToList();
        var pageIds = (await db.Pages.AsNoTracking()
                .Where(p => p.WorkspaceId == workspaceId && p.DeletedUtc == null)
                .OrderBy(p => p.CreatedUtc).ThenBy(p => p.Id)
                .Select(p => new { p.Id, p.FolderId })
                .ToListAsync(cancellationToken))
            .Where(p => folderIds.Contains(p.FolderId))
            .Select(p => p.Id)
            .ToList();

        var grants = (await db.Grants.AsNoTracking().Where(g => g.WorkspaceId == workspaceId).ToListAsync(cancellationToken))
            .ToLookup(g => (g.ItemType, g.ItemId));
        var tags = await db.Tags.AsNoTracking().Where(t => t.WorkspaceId == workspaceId).OrderBy(t => t.Name).ToListAsync(cancellationToken);
        var itemTags = (await db.ItemTags.AsNoTracking().Where(i => db.Tags.Any(t => t.Id == i.TagId && t.WorkspaceId == workspaceId)).ToListAsync(cancellationToken))
            .ToLookup(i => (i.ItemType, i.ItemId), i => i.TagId);
        var teams = await db.Teams.AsNoTracking().Where(t => t.WorkspaceId == workspaceId).OrderBy(t => t.Name).ToListAsync(cancellationToken);
        var teamMembers = (await db.TeamMembers.AsNoTracking().Where(m => db.Teams.Any(t => t.Id == m.TeamId && t.WorkspaceId == workspaceId)).ToListAsync(cancellationToken))
            .ToLookup(m => m.TeamId, m => m.UserId);
        var members = await db.WorkspaceMembers.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.WorkspaceId == workspaceId)
            .OrderBy(m => m.JoinedUtc)
            .ToListAsync(cancellationToken);
        var rules = await db.RedactionRules.AsNoTracking().Where(r => r.WorkspaceId == workspaceId).OrderBy(r => r.CreatedUtc).ToListAsync(cancellationToken);
        var people = await PeopleAsync(workspaceId, members.Select(m => m.UserId).Concat(folders.Select(f => f.OwnerUserId).OfType<Guid>()), cancellationToken);

        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var files = new FileWriter(zip, blobs);
        var logo = workspace.LogoBlobKey is { } logoKey ? await files.AddAsync(logoKey, cancellationToken) : null;
        var manifest = new WorkspaceManifest
        {
            Format = WorkspaceArchive.Format,
            SchemaVersion = WorkspaceArchive.SchemaVersion,
            Generator = "Nabu " + AppVersion,
            ExportedUtc = time.GetUtcNow().UtcDateTime,
            Workspace = new WorkspaceRecord
            {
                Id = workspace.Id,
                Name = workspace.Name,
                Slug = workspace.Slug,
                CreatedUtc = workspace.CreatedUtc,
                Logo = logo,
                Settings = new WorkspaceSettingsRecord
                {
                    DefaultLinkAccess = workspace.DefaultLinkAccess,
                    AllowPublicLinks = workspace.AllowPublicLinks,
                    AllowGuests = workspace.AllowGuests,
                    RequirePublicLinkPassword = workspace.RequirePublicLinkPassword,
                    MaxLinkExpiryDays = workspace.MaxLinkExpiryDays,
                    TrashRetentionDays = workspace.TrashRetentionDays,
                    AutoZoom = workspace.AutoZoom,
                    RequireTwoFactor = workspace.RequireTwoFactor,
                    OriginalsPolicy = workspace.OriginalsPolicy,
                    RedactionReviewDays = workspace.RedactionReviewDays,
                    Redaction = ParseJson(workspace.RedactionSettingsJson),
                    EmbedSites = workspace.EmbedOrigins?.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                    BrandColour = workspace.BrandColour,
                    ExportFooter = workspace.ExportFooter,
                    ShowNabuCredit = workspace.ShowNabuCredit,
                },
            },
            People = people,
            Members = [.. members.Select(m => new MemberRecord { Person = m.UserId, Role = m.Role, JoinedUtc = m.JoinedUtc, DeactivatedUtc = m.DeactivatedUtc })],
            Teams = [.. teams.Select(t => new TeamRecord { Id = t.Id, Name = t.Name, CreatedUtc = t.CreatedUtc, Members = [.. teamMembers[t.Id]] })],
            Tags = [.. tags.Select(t => new TagRecord { Id = t.Id, Name = t.Name, Colour = t.Colour })],
            RedactionRules = [.. rules.Select(r => new RedactionRuleRecord { Kind = r.Kind, Name = r.Name, Value = r.Value, Enabled = r.Enabled })],
            Folders = [.. folders.Select(f => new FolderRecord
            {
                Id = f.Id,
                Parent = f.ParentId,
                Name = f.Name,
                Kind = f.Kind,
                Owner = f.OwnerUserId,
                Restricted = f.IsRestricted,
                RequiredApprovals = f.RequiredApprovals,
                CreatedUtc = f.CreatedUtc,
                Tags = [.. itemTags[(ItemType.Folder, f.Id)]],
                Grants = Grants(grants[(ItemType.Folder, f.Id)]),
            })],
            Guides = [.. guideIds.Select((_, i) => WorkspaceArchive.GuidePath(i + 1))],
            Pages = [.. pageIds.Select((_, i) => WorkspaceArchive.PagePath(i + 1))],
        };
        await WriteJsonAsync(zip, WorkspaceArchive.ManifestEntry, manifest, cancellationToken);

        int steps = 0, comments = 0;
        for (var start = 0; start < guideIds.Count; start += GuideBatch)
        {
            var batch = guideIds.Skip(start).Take(GuideBatch).ToList();
            var guides = await db.Guides.AsNoTracking().Where(g => batch.Contains(g.Id)).ToDictionaryAsync(g => g.Id, cancellationToken);
            var batchSteps = (await db.Steps.AsNoTracking().Where(s => batch.Contains(s.GuideId)).OrderBy(s => s.SortOrder).ToListAsync(cancellationToken))
                .ToLookup(s => s.GuideId);
            var batchComments = (await db.Comments.AsNoTracking()
                    .Where(c => c.WorkspaceId == workspaceId && c.ItemType == ItemType.Guide && batch.Contains(c.ItemId))
                    .OrderBy(c => c.CreatedUtc).ThenBy(c => c.Id)
                    .ToListAsync(cancellationToken))
                .ToLookup(c => c.ItemId);
            for (var i = 0; i < batch.Count; i++)
            {
                // A guide deleted while the file was being written is left out; the import notes the missing entry.
                if (!guides.TryGetValue(batch[i], out var guide))
                {
                    continue;
                }

                var stepRecords = new List<StepRecord>();
                foreach (var step in batchSteps[guide.Id])
                {
                    stepRecords.Add(await StepAsync(step, files, cancellationToken));
                }

                var commentRecords = batchComments[guide.Id].OrderBy(c => c.ThreadId is null ? 0 : 1).Select(CommentOf).ToList();
                steps += stepRecords.Count;
                comments += commentRecords.Count;
                await WriteJsonAsync(zip, WorkspaceArchive.GuidePath(start + i + 1), new GuideRecord
                {
                    Id = guide.Id,
                    Folder = guide.FolderId,
                    Owner = guide.OwnerId,
                    Title = guide.Title,
                    DescriptionHtml = guide.DescriptionHtml,
                    Status = guide.Status,
                    Language = guide.Language,
                    SourceDomain = guide.SourceDomain,
                    SourceApp = guide.SourceApp,
                    CreatedUtc = guide.CreatedUtc,
                    UpdatedUtc = guide.UpdatedUtc,
                    Tags = [.. itemTags[(ItemType.Guide, guide.Id)]],
                    Grants = Grants(grants[(ItemType.Guide, guide.Id)]),
                    Steps = stepRecords,
                    Comments = commentRecords,
                }, cancellationToken);
            }
        }

        var pages = await WritePagesAsync(zip, pageIds, files, cancellationToken);
        await events.PublishAsync(new WorkspaceExported(guideIds.Count, files.Count) { WorkspaceId = workspaceId }, cancellationToken);
        LogExported(workspaceId, guideIds.Count, files.Count);
        return new WorkspaceExportResult(workspace.Name, guideIds.Count, steps, comments, files.Count, files.Bytes, files.Missing, pages);
    }

    /// <summary>PAG-01 (ADR 0059): the pages, each with its blocks in order and their files; returns how many were written.</summary>
    private async Task<int> WritePagesAsync(ZipArchive zip, List<Guid> pageIds, FileWriter files, CancellationToken cancellationToken)
    {
        var written = 0;
        for (var start = 0; start < pageIds.Count; start += GuideBatch)
        {
            var batch = pageIds.Skip(start).Take(GuideBatch).ToList();
            var pages = await db.Pages.AsNoTracking().Where(p => batch.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
            var blocks = (await db.PageBlocks.AsNoTracking()
                    .Where(b => batch.Contains(b.PageId))
                    .OrderBy(b => b.SortOrder).ThenBy(b => b.CreatedUtc)
                    .ToListAsync(cancellationToken))
                .ToLookup(b => b.PageId);
            for (var i = 0; i < batch.Count; i++)
            {
                // A page deleted while the file was being written is left out; the import notes the missing entry.
                if (!pages.TryGetValue(batch[i], out var page))
                {
                    continue;
                }

                var records = new List<PageBlockRecord>();
                foreach (var block in blocks[page.Id])
                {
                    records.Add(new PageBlockRecord
                    {
                        Id = block.Id,
                        Kind = block.Kind,
                        Html = block.Html,
                        Text = block.Text,
                        Level = block.Level,
                        Guide = block.GuideId,
                        CalloutStyle = block.CalloutStyle,
                        VideoProvider = block.VideoProvider,
                        VideoId = block.VideoId,
                        File = block.FileKey is { } key ? await files.AddAsync(key, cancellationToken) : null,
                        FileName = block.FileName,
                        Width = block.Width,
                        Height = block.Height,
                        CreatedUtc = block.CreatedUtc,
                        UpdatedUtc = block.UpdatedUtc,
                    });
                }

                await WriteJsonAsync(zip, WorkspaceArchive.PagePath(start + i + 1), new PageRecord
                {
                    Id = page.Id,
                    Folder = page.FolderId,
                    Owner = page.OwnerId,
                    Title = page.Title,
                    Language = page.Language,
                    CreatedUtc = page.CreatedUtc,
                    UpdatedUtc = page.UpdatedUtc,
                    Blocks = records,
                }, cancellationToken);
                written++;
            }
        }

        return written;
    }

    /// <summary>
    /// Everyone the file refers to: members, owners of personal spaces, guides and pages, team members, and the authors,
    /// resolvers and people mentioned of comments. Erased people (ADM-09) have their placeholder name and no address.
    /// </summary>
    private async Task<IReadOnlyList<PersonRecord>> PeopleAsync(Guid workspaceId, IEnumerable<Guid> known, CancellationToken cancellationToken)
    {
        var ids = known.ToHashSet();
        ids.UnionWith(await db.Guides.AsNoTracking().Where(g => g.WorkspaceId == workspaceId && g.DeletedUtc == null).Select(g => g.OwnerId).Distinct().ToListAsync(cancellationToken));
        ids.UnionWith(await db.Pages.AsNoTracking().Where(p => p.WorkspaceId == workspaceId && p.DeletedUtc == null).Select(p => p.OwnerId).Distinct().ToListAsync(cancellationToken));
        ids.UnionWith(await db.TeamMembers.AsNoTracking().Where(m => db.Teams.Any(t => t.Id == m.TeamId && t.WorkspaceId == workspaceId)).Select(m => m.UserId).Distinct().ToListAsync(cancellationToken));
        var commenters = await db.Comments.AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId)
            .Select(c => new { c.AuthorId, c.ResolvedById, c.DeletedById })
            .Distinct()
            .ToListAsync(cancellationToken);
        ids.UnionWith(commenters.SelectMany(c => new[] { (Guid?)c.AuthorId, c.ResolvedById, c.DeletedById }).OfType<Guid>());
        ids.UnionWith(await db.CommentMentions.AsNoTracking()
            .Where(m => db.Comments.Any(c => c.Id == m.CommentId && c.WorkspaceId == workspaceId))
            .Select(m => m.UserId)
            .Distinct()
            .ToListAsync(cancellationToken));

        var list = ids.ToList();
        var users = await db.Users.AsNoTracking()
            .Where(u => list.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.Email, u.ErasedUtc })
            .ToDictionaryAsync(u => u.Id, cancellationToken);
        return [.. list.OrderBy(id => id).Select(id => users.TryGetValue(id, out var user)
            ? new PersonRecord { Id = id, Name = user.DisplayName, Email = user.ErasedUtc is null ? user.Email : null }
            : new PersonRecord { Id = id, Name = "Unknown person" })];
    }

    private static async Task<StepRecord> StepAsync(Step step, FileWriter files, CancellationToken cancellationToken)
    {
        var image = step.ImageBlobKey is { } key && await files.AddAsync(key, cancellationToken) is { } path
            ? new ImageRecord { Path = path, Width = step.ImageWidth ?? 0, Height = step.ImageHeight ?? 0 }
            : null;
        var original = image is not null && step.OriginalBlobKey is { } originalKey ? await files.AddAsync(originalKey, cancellationToken) : null;
        return new StepRecord
        {
            Id = step.Id,
            Kind = step.Kind,
            CalloutStyle = step.CalloutStyle,
            Action = step.ActionType,
            InstructionHtml = step.InstructionHtml,
            PageUrl = step.PageUrl,
            PageTitle = step.PageTitle,
            TypedValue = step.TypedValue,
            Target = ParseJson(step.TargetJson),
            Image = image,
            View = image is null ? null : ParseJson(step.ViewJson),
            Original = original,
            NeedsReview = step.NeedsReview,
            FlattenDueUtc = image is null ? null : step.FlattenDueUtc,
            FlattenedUtc = step.ImageFlattenedUtc,
            CreatedUtc = step.CreatedUtc,
            UpdatedUtc = step.UpdatedUtc,
        };
    }

    private static CommentRecord CommentOf(Comment comment) => new()
    {
        Id = comment.Id,
        Thread = comment.ThreadId,
        Step = comment.StepId,
        Author = comment.AuthorId,
        Body = comment.DeletedUtc is null ? comment.Body : null,
        CreatedUtc = comment.CreatedUtc,
        EditedUtc = comment.EditedUtc,
        ResolvedUtc = comment.ResolvedUtc,
        ResolvedBy = comment.ResolvedById,
        DeletedUtc = comment.DeletedUtc,
        DeletedBy = comment.DeletedById,
    };

    private static List<GrantRecord> Grants(IEnumerable<Grant> grants) =>
        [.. grants.Where(g => g.Level > AccessLevel.None).Select(g => new GrantRecord
        {
            Person = g.PrincipalType == PrincipalType.User ? g.PrincipalId : null,
            Team = g.PrincipalType == PrincipalType.Team ? g.PrincipalId : null,
            Level = g.Level,
        })];

    private static JsonElement? ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task WriteJsonAsync<T>(ZipArchive zip, string path, T value, CancellationToken cancellationToken)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await JsonSerializer.SerializeAsync(stream, value, WorkspaceArchive.Json, cancellationToken);
    }

    private static string AppVersion =>
        typeof(WorkspaceExporter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>Writes each stored file once, by its key, as the server's store reads it (decrypted).</summary>
    private sealed class FileWriter(ZipArchive zip, IBlobStore blobs)
    {
        private readonly Dictionary<string, string?> _written = new(StringComparer.Ordinal);

        public List<string> Missing { get; } = [];

        public int Count { get; private set; }

        public long Bytes { get; private set; }

        /// <summary>The file's path in the archive, or null when the store does not have it.</summary>
        public async Task<string?> AddAsync(string key, CancellationToken cancellationToken)
        {
            if (_written.TryGetValue(key, out var known))
            {
                return known;
            }

            string? path = null;
            if (BlobKeys.IsValid(key))
            {
                await using var source = await blobs.OpenReadAsync(key, cancellationToken);
                if (source is not null)
                {
                    path = WorkspaceArchive.FilePath(key);
                    var entry = zip.CreateEntry(path, CompressionLevel.NoCompression);
                    await using var target = entry.Open();
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        Bytes += read;
                    }

                    Count++;
                }
            }

            if (path is null)
            {
                Missing.Add(key);
            }

            _written[key] = path;
            return path;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workspace {WorkspaceId} exported: {Guides} guides and {Files} files.")]
    private partial void LogExported(Guid workspaceId, int guides, int files);
}
