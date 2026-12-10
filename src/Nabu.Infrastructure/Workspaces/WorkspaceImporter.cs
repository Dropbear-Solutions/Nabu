using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Comments;
using Nabu.Core.Events;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Library;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Core.Privacy;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Privacy;
using Nabu.Infrastructure.Recordings;
using Nabu.Infrastructure.Storage;

namespace Nabu.Infrastructure.Workspaces;

/// <summary>EXP-08: what to import a workspace file as.</summary>
public sealed record WorkspaceImportRequest
{
    /// <summary>
    /// The person the import is for: the Owner of a new workspace, or an Owner or Admin of the existing one. Guides
    /// whose owner has no account here (or, in an existing workspace, no membership) become theirs.
    /// </summary>
    public required string ImporterEmail { get; init; }

    /// <summary>A new workspace's name; the file's when left out.</summary>
    public string? Name { get; init; }

    /// <summary>The slug of an existing workspace to import into, inside a new Restricted folder; null for a new workspace.</summary>
    public string? IntoSlug { get; init; }
}

/// <summary>Someone in the file who has no account here (or no membership of the existing workspace).</summary>
public sealed record UnmatchedPerson(string Name, string? Email, int GuidesReassigned, int GrantsDropped, int CommentsReattributed, int PagesReassigned = 0);

/// <summary>EXP-08: what an import did (C15: "a report lists what was mapped").</summary>
public sealed record WorkspaceImportReport(
    Guid WorkspaceId,
    string WorkspaceName,
    string Slug,
    Guid? FolderId,
    int PeopleMatched,
    int Members,
    int Teams,
    int Tags,
    int Folders,
    int Guides,
    int Steps,
    int Images,
    int Comments,
    int Grants,
    IReadOnlyList<UnmatchedPerson> Unmatched,
    IReadOnlyList<string> Notes,
    int Pages = 0);

/// <summary>
/// EXP-08 (ADR 0051, C15): imports a workspace file (<see cref="WorkspaceArchive"/>) into a new workspace, or into a new
/// Restricted folder of an existing one. Everything gets new IDs. People are matched by verified email address: to
/// accounts on this server for a new workspace (the file's members become members again, in their roles), to members
/// for an existing one; what belonged to someone not matched goes to the importing person, and the report says so.
/// <para>
/// The file is untrusted, whoever wrote it: entries are read only by the paths <c>workspace.json</c> names and never
/// unpacked to disk, each with a size limit; every value is checked as the web checks it (names, rich text through the
/// sanitiser, editing layers clamped to their image, redaction rules compiled); every image is decoded and encoded
/// again before it is stored, and a page's video only if it is an MP4 (ADR 0059). A step whose layers cannot be read
/// loses its screenshot rather than show it unblurred. Images and the pages' files are stored first; then everything
/// else is written in one transaction, so an import that fails leaves nothing behind but files the storage clean-up
/// removes (ADR 0027).
/// </para>
/// </summary>
public sealed partial class WorkspaceImporter(
    NabuDbContext db,
    WorkspaceService workspaces,
    WorkspaceSlugs slugs,
    ContentStore content,
    IBlobStore blobs,
    IImageProcessor images,
    RichTextSanitizer sanitizer,
    ILookupNormalizer normalizer,
    IDomainEvents events,
    IJobQueue jobs,
    IOptions<PageOptions> pageOptions,
    IStringLocalizer l,
    TimeProvider time,
    ILogger<WorkspaceImporter> logger)
{
    /// <summary>Guides written per save; the change tracker is emptied after each batch.</summary>
    private const int GuideBatch = 25;

    private const int MaxRequiredApprovals = 10;

    private static readonly ImageProcessingOptions LogoOptions = new() { MaxWidth = 512, MaxHeight = 160, MaxInputBytes = 2 * 1024 * 1024 };

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<WorkspaceImportReport> ImportAsync(Stream file, WorkspaceImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(request);
        using var zip = Open(file);
        var manifest = await ReadManifestAsync(zip, cancellationToken);
        var importer = await FindImporterAsync(request.ImporterEmail, cancellationToken);
        Workspace? target = null;
        if (request.IntoSlug is { } slug)
        {
            var wanted = slug.Trim().ToLowerInvariant();
            target = await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(w => w.Slug == wanted, cancellationToken)
                ?? throw new InvalidOperationException($"There is no workspace at /w/{wanted}.");
            var role = await db.WorkspaceMembers.AsNoTracking()
                .Where(m => m.WorkspaceId == target.Id && m.UserId == importer.Id)
                .Select(m => (WorkspaceRole?)m.Role)
                .SingleOrDefaultAsync(cancellationToken);
            if (role is not (WorkspaceRole.Owner or WorkspaceRole.Admin))
            {
                throw new InvalidOperationException($"{request.ImporterEmail} must be an Owner or Admin of that workspace to import into it.");
            }
        }

        var accounts = await MatchPeopleAsync(manifest, target?.Id, cancellationToken);
        var policy = target?.OriginalsPolicy ?? Settings(manifest.Workspace.Settings).OriginalsPolicy;
        var notes = new List<string>();
        var stored = await StoreImagesAsync(zip, manifest, policy == OriginalsPolicy.KeepForAdmins, notes, cancellationToken);
        var pageFiles = await StorePageFilesAsync(zip, manifest, notes, cancellationToken);
        var logo = target is null && manifest.Workspace.Logo is { } logoPath ? await ProcessLogoAsync(zip, logoPath, notes, cancellationToken) : null;

        var strategy = db.Database.CreateExecutionStrategy();
        var report = await strategy.ExecuteAsync(
            async ct =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var run = new ImportRun(manifest, importer, target, accounts, stored, [.. notes]) { PageFiles = pageFiles };
                var result = await ImportCoreAsync(zip, run, request, ct);
                await transaction.CommitAsync(ct);
                return result;
            },
            cancellationToken);

        if (logo is not null)
        {
            await SetLogoAsync(report.WorkspaceId, logo, cancellationToken);
        }

        LogImported(report.WorkspaceId, report.Guides, report.Unmatched.Count);
        return report;
    }

    private async Task<WorkspaceImportReport> ImportCoreAsync(ZipArchive zip, ImportRun run, WorkspaceImportRequest request, CancellationToken cancellationToken)
    {
        var manifest = run.Manifest;
        string name, slug;
        if (run.Target is null)
        {
            var workspace = workspaces.StageWorkspace(request.Name ?? manifest.Workspace.Name, run.Importer.Id);
            var settings = Settings(manifest.Workspace.Settings);
            workspace.DefaultLinkAccess = settings.DefaultLinkAccess;
            workspace.AllowPublicLinks = settings.AllowPublicLinks;
            workspace.AllowGuests = settings.AllowGuests;
            workspace.RequirePublicLinkPassword = settings.RequirePublicLinkPassword;
            workspace.MaxLinkExpiryDays = settings.MaxLinkExpiryDays;
            workspace.TrashRetentionDays = settings.TrashRetentionDays;
            workspace.AutoZoom = settings.AutoZoom;
            workspace.RequireTwoFactor = settings.RequireTwoFactor;
            workspace.OriginalsPolicy = settings.OriginalsPolicy;
            workspace.RedactionReviewDays = settings.RedactionReviewDays;
            workspace.RedactionSettingsJson = settings.RedactionSettingsJson;
            workspace.EmbedOrigins = settings.EmbedOrigins;
            workspace.BrandColour = settings.BrandColour;
            workspace.ExportFooter = settings.ExportFooter;
            workspace.ShowNabuCredit = settings.ShowNabuCredit;
            await db.SaveChangesAsync(cancellationToken);
            slug = await slugs.AssignAsync(workspace.Id, cancellationToken);
            name = workspace.Name;
            run.WorkspaceId = workspace.Id;
            run.Policy = workspace.OriginalsPolicy;
            AddMembers(run);
            AddRedactionRules(run);
        }
        else
        {
            name = run.Target.Name;
            slug = run.Target.Slug ?? string.Empty;
            run.WorkspaceId = run.Target.Id;
            run.Policy = run.Target.OriginalsPolicy;
            await FolderService.LockTreeAsync(db, run.WorkspaceId, cancellationToken);
            foreach (var member in await db.WorkspaceMembers.AsNoTracking().Where(m => m.WorkspaceId == run.WorkspaceId).ToListAsync(cancellationToken))
            {
                run.Roles[member.UserId] = member.Role;
            }

            run.Wrapper = NewFolder(run, null, l["Imported from {0}", manifest.Workspace.Name].Value, restricted: true, Now);
            run.FoldersAdded--;
        }

        await AddTeamsAsync(run, cancellationToken);
        await AddTagsAsync(run, cancellationToken);
        AddFolders(run);
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        var seen = new HashSet<Guid>();
        var pending = 0;
        foreach (var path in manifest.Guides)
        {
            var guide = await ReadGuideAsync(zip, path, run.Notes, cancellationToken);
            if (guide is null || !seen.Add(guide.Id))
            {
                continue;
            }

            AddGuide(run, guide);
            if (++pending == GuideBatch)
            {
                await db.SaveChangesAsync(cancellationToken);
                db.ChangeTracker.Clear();
                pending = 0;
            }
        }

        // PAG-01 (ADR 0059): the pages, after the guides they show.
        var seenPages = new HashSet<Guid>();
        pending = 0;
        foreach (var path in manifest.Pages)
        {
            var page = await ReadPageAsync(zip, path, run.Notes, cancellationToken);
            if (page is null || !seenPages.Add(page.Id))
            {
                continue;
            }

            AddPage(run, page);
            if (++pending == GuideBatch)
            {
                await db.SaveChangesAsync(cancellationToken);
                db.ChangeTracker.Clear();
                pending = 0;
            }
        }

        // PRV-07: without originals kept, screenshots blurred but never reviewed start their review clock.
        if (run.Policy == OriginalsPolicy.KeepNone)
        {
            jobs.Enqueue(new ScheduleRedactionReviewJob(run.WorkspaceId, Guid.Empty), workspaceId: run.WorkspaceId);
        }

        var unmatched = run.UnmatchedPeople();
        events.Raise(new WorkspaceImported(manifest.Workspace.Name, run.GuidesAdded, unmatched.Count, run.Wrapper?.Id) { WorkspaceId = run.WorkspaceId });
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return new WorkspaceImportReport(
            run.WorkspaceId,
            name,
            slug,
            run.Wrapper?.Id,
            run.Accounts.Count,
            run.MembersAdded,
            run.Teams.Count,
            run.Tags.Count,
            run.FoldersAdded,
            run.GuidesAdded,
            run.StepsAdded,
            run.ImagesUsed.Count,
            run.CommentsAdded,
            run.GrantsAdded,
            unmatched,
            run.Notes,
            run.PagesAdded);
    }

    /// <summary>New workspace: the file's members who have an account here, in their roles (the importer is already Owner).</summary>
    private void AddMembers(ImportRun run)
    {
        run.Roles[run.Importer.Id] = WorkspaceRole.Owner;
        foreach (var member in run.Manifest.Members)
        {
            if (!run.Accounts.TryGetValue(member.Person, out var userId) || run.Roles.ContainsKey(userId) || run.Deactivated.Contains(userId)
                || !Enum.IsDefined(member.Role))
            {
                continue;
            }

            db.WorkspaceMembers.Add(new WorkspaceMember
            {
                WorkspaceId = run.WorkspaceId,
                UserId = userId,
                Role = member.Role,
                JoinedUtc = Past(member.JoinedUtc),
                DeactivatedUtc = member.DeactivatedUtc is { } deactivated ? Past(deactivated) : null,
            });
            if (member.DeactivatedUtc is null)
            {
                run.Roles[userId] = member.Role;
            }
            else
            {
                // USR-08: deactivated there, deactivated here: kept for the record, with no access.
                run.Deactivated.Add(userId);
            }

            run.MembersAdded++;
            events.Raise(new MemberJoined(userId, member.Role.ToString(), MemberJoined.ViaImport) { WorkspaceId = run.WorkspaceId, ActorUserId = userId });
        }
    }

    /// <summary>New workspace: the file's redaction rules, each checked as the settings page checks one (PRV-03).</summary>
    private void AddRedactionRules(ImportRun run)
    {
        var added = 0;
        foreach (var rule in run.Manifest.RedactionRules)
        {
            var check = Enum.IsDefined(rule.Kind) ? RedactionChecks.CheckRule(rule.Kind, rule.Name, rule.Value, l) : null;
            if (check is null || check.Errors.Count > 0 || added == RedactionRule.MaxPerWorkspace)
            {
                run.Notes.Add($"The redaction rule \"{Shorten(rule.Name, 100)}\" was left out: it is not valid here.");
                continue;
            }

            db.RedactionRules.Add(new RedactionRule
            {
                WorkspaceId = run.WorkspaceId,
                Kind = rule.Kind,
                Name = check.Name,
                Value = check.Value,
                Enabled = rule.Enabled,
                CreatedUtc = Now,
                CreatedById = run.Importer.Id,
                UpdatedUtc = Now,
            });
            added++;
        }
    }

    /// <summary>Teams, with their members who are members here. In an existing workspace a name already used gets a suffix.</summary>
    private async Task AddTeamsAsync(ImportRun run, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(
            await db.Teams.AsNoTracking().Where(t => t.WorkspaceId == run.WorkspaceId).Select(t => t.Name).ToListAsync(cancellationToken),
            StringComparer.OrdinalIgnoreCase);
        foreach (var record in run.Manifest.Teams.DistinctBy(t => t.Id))
        {
            var clean = CleanName(record.Name, Team.NameMaxLength) ?? l["Imported team"].Value;
            var team = new Team { WorkspaceId = run.WorkspaceId, Name = Unique(clean, Team.NameMaxLength, names), CreatedUtc = Past(record.CreatedUtc), CreatedByUserId = run.Importer.Id };
            names.Add(team.Name);
            db.Teams.Add(team);
            run.Teams[record.Id] = team.Id;
            foreach (var userId in record.Members.Select(p => run.Accounts.TryGetValue(p, out var u) ? u : (Guid?)null).OfType<Guid>().Distinct())
            {
                if (run.Roles.ContainsKey(userId))
                {
                    db.TeamMembers.Add(new TeamMember { TeamId = team.Id, UserId = userId, AddedUtc = Now });
                }
            }
        }
    }

    /// <summary>Tags; in an existing workspace a tag with the same name is used rather than a second one made.</summary>
    private async Task AddTagsAsync(ImportRun run, CancellationToken cancellationToken)
    {
        var existing = await db.Tags.AsNoTracking().Where(t => t.WorkspaceId == run.WorkspaceId).ToDictionaryAsync(t => t.NormalizedName, t => t.Id, cancellationToken);
        foreach (var record in run.Manifest.Tags.DistinctBy(t => t.Id))
        {
            if (Tag.Clean(record.Name) is not { } clean)
            {
                continue;
            }

            var normalized = Tag.Normalize(clean);
            if (!existing.TryGetValue(normalized, out var id))
            {
                var tag = new Tag
                {
                    WorkspaceId = run.WorkspaceId,
                    Name = clean,
                    NormalizedName = normalized,
                    Colour = record.Colour is { } colour && Tag.Colours.Contains(colour) ? colour : null,
                    CreatedUtc = Now,
                    CreatedByUserId = run.Importer.Id,
                };
                db.Tags.Add(tag);
                id = tag.Id;
                existing[normalized] = id;
            }

            run.Tags[record.Id] = id;
        }
    }

    /// <summary>
    /// The folder tree, parents first, with new paths and Restricted boundaries (ADR 0026). A personal space stays
    /// personal when its person is a member here (new workspace only); otherwise it becomes a Restricted folder named
    /// after them, which only Owners, Admins and the people it is shared with see.
    /// </summary>
    private void AddFolders(ImportRun run)
    {
        var records = run.Manifest.Folders.DistinctBy(f => f.Id).ToDictionary(f => f.Id);
        var pending = records.Values.ToList();
        var personal = new HashSet<Guid>();
        while (pending.Count > 0)
        {
            var placed = 0;
            foreach (var record in pending.ToList())
            {
                Folder? parent = null;
                if (record.Parent is { } parentId && !run.Folders.TryGetValue(parentId, out parent))
                {
                    if (records.ContainsKey(parentId))
                    {
                        continue;
                    }

                    run.Notes.Add($"The folder \"{Shorten(record.Name, 100)}\" had no parent in the file; it was put at the top.");
                }

                pending.Remove(record);
                placed++;
                var owner = record.Kind == FolderKind.Personal && record.Owner is { } ownerId && run.Accounts.TryGetValue(ownerId, out var user) ? user : (Guid?)null;
                Folder folder;
                if (record.Kind == FolderKind.Personal && parent is null && run.Target is null
                    && owner is { } personalOwner && run.Roles.GetValueOrDefault(personalOwner, WorkspaceRole.Guest) >= WorkspaceRole.Viewer && personal.Add(personalOwner))
                {
                    folder = NewFolder(run, null, FolderService.PersonalName, restricted: true, record.CreatedUtc);
                    folder.Kind = FolderKind.Personal;
                    folder.OwnerUserId = personalOwner;
                    AddGrant(run, ItemType.Folder, folder.Id, PrincipalType.User, personalOwner, AccessLevel.Manage);
                }
                else if (record.Kind == FolderKind.Personal)
                {
                    var ownerName = record.Owner is { } id ? run.NameOf(id) : l["Unknown person"].Value;
                    folder = NewFolder(run, parent, l["{0}'s personal space", ownerName].Value, restricted: true, record.CreatedUtc);
                }
                else
                {
                    folder = NewFolder(run, parent, CleanName(record.Name, Folder.NameMaxLength) ?? l["Folder"].Value, record.Restricted, record.CreatedUtc);
                }

                folder.RequiredApprovals = Math.Clamp(record.RequiredApprovals, 0, MaxRequiredApprovals);
                run.Folders[record.Id] = folder;
                AddGrants(run, ItemType.Folder, folder.Id, record.Grants);
                AddTags(run, ItemType.Folder, folder.Id, record.Tags);
            }

            if (placed == 0)
            {
                throw new InvalidOperationException("The file's folders do not form a tree: some are inside each other.");
            }
        }
    }

    private Folder NewFolder(ImportRun run, Folder? parent, string name, bool restricted, DateTime createdUtc)
    {
        parent ??= run.Wrapper;
        var id = Guid.CreateVersion7();
        var path = Folder.PathFor(parent?.Path, id);
        if (Folder.DepthOf(path) > Folder.MaxDepth)
        {
            throw new InvalidOperationException(run.Wrapper is null
                ? $"The file has folders more than {Folder.MaxDepth} deep."
                : $"The file has folders {Folder.MaxDepth} deep, which do not fit inside a folder of this workspace: import it as a new workspace.");
        }

        var folder = new Folder
        {
            Id = id,
            WorkspaceId = run.WorkspaceId,
            ParentId = parent?.Id,
            Name = Shorten(name, Folder.NameMaxLength),
            Path = path,
            BoundaryPath = restricted ? path : parent?.BoundaryPath,
            Kind = FolderKind.Shared,
            IsRestricted = restricted,
            CreatedUtc = Past(createdUtc),
            CreatedByUserId = run.Importer.Id,
        };
        db.Folders.Add(folder);
        run.FoldersAdded++;
        return folder;
    }

    private void AddGuide(ImportRun run, GuideRecord record)
    {
        var guideId = Guid.CreateVersion7();
        var folder = run.Folders.TryGetValue(record.Folder, out var known) ? known : OrphanFolder(run);
        var description = Rich(record.DescriptionHtml, Guide.DescriptionMaxLength);
        var guide = new Guide
        {
            Id = guideId,
            WorkspaceId = run.WorkspaceId,
            OwnerId = OwnerOf(run, record.Owner),
            FolderId = folder.Id,
            Title = CleanName(record.Title, Guide.TitleMaxLength) ?? l["Untitled guide"].Value,
            DescriptionHtml = description.Html,
            DescriptionText = description.Text,
            Language = GuideLanguages.For(record.Language),
            SourceDomain = record.SourceDomain is { Length: > 0 and <= Guide.SourceDomainMaxLength } domain && Uri.CheckHostName(domain) != UriHostNameType.Unknown ? domain : null,
            SourceApp = CleanName(record.SourceApp, Guide.SourceAppMaxLength),
            Status = Enum.IsDefined(record.Status) ? record.Status : GuideStatus.Draft,
            CreatedUtc = Past(record.CreatedUtc),
            UpdatedUtc = Past(record.UpdatedUtc),
        };
        db.Guides.Add(guide);
        run.GuideIds[record.Id] = guideId;

        var steps = new Dictionary<Guid, Guid>();
        var hasImages = false;
        foreach (var (step, index) in record.Steps.DistinctBy(s => s.Id).Take(Guide.MaxSteps).Select((s, i) => (s, i)))
        {
            var row = StepOf(run, guide, step, index);
            db.Steps.Add(row);
            steps[step.Id] = row.Id;
            hasImages |= row.ImageBlobKey is not null;
            run.StepsAdded++;
        }

        if (record.Steps.Count > Guide.MaxSteps)
        {
            run.Notes.Add($"\"{guide.Title}\" had more than {Guide.MaxSteps} steps; the rest were left out.");
        }

        AddGrants(run, ItemType.Guide, guideId, record.Grants);
        AddTags(run, ItemType.Guide, guideId, record.Tags);
        AddComments(run, guide, record.Comments, steps);
        if (hasImages)
        {
            jobs.Enqueue(new RenderStepImagesJob(guideId), workspaceId: run.WorkspaceId);
        }

        run.GuidesAdded++;
    }

    /// <summary>PAG-01 (ADR 0059): a page, with its blocks checked as the page editor checks them.</summary>
    private void AddPage(ImportRun run, PageRecord record)
    {
        var folder = run.Folders.TryGetValue(record.Folder, out var known) ? known : OrphanFolder(run);
        var page = new Page
        {
            WorkspaceId = run.WorkspaceId,
            OwnerId = OwnerOf(run, record.Owner, page: true),
            FolderId = folder.Id,
            Title = CleanName(record.Title, Page.TitleMaxLength) ?? l["Untitled page"].Value,
            Language = GuideLanguages.For(record.Language),
            CreatedUtc = Past(record.CreatedUtc),
            UpdatedUtc = Past(record.UpdatedUtc),
        };
        db.Pages.Add(page);

        var order = 0;
        var left = 0;
        foreach (var blockRecord in record.Blocks.DistinctBy(b => b.Id).Take(Page.MaxBlocks))
        {
            if (BlockOf(run, page, blockRecord, order) is not { } block)
            {
                left++;
                continue;
            }

            db.PageBlocks.Add(block);
            order++;
        }

        if (record.Blocks.Count > Page.MaxBlocks)
        {
            run.Notes.Add($"\"{page.Title}\" had more than {Page.MaxBlocks} blocks; the rest were left out.");
        }

        if (left > 0)
        {
            run.Notes.Add($"\"{page.Title}\": {left} blocks were left out (a guide that is not in the file, an empty heading or an unknown kind of block).");
        }

        run.PagesAdded++;
    }

    /// <summary>A block of an imported page, or null when it cannot be kept.</summary>
    private PageBlock? BlockOf(ImportRun run, Page page, PageBlockRecord record, int index)
    {
        var block = new PageBlock { PageId = page.Id, SortOrder = index, Kind = record.Kind, CreatedUtc = Past(record.CreatedUtc), UpdatedUtc = Past(record.UpdatedUtc) };
        switch (record.Kind)
        {
            case PageBlockKind.Heading when CleanName(record.Text, PageBlock.HeadingMaxLength) is { } heading:
                (block.Text, block.Level) = (heading, record.Level is 3 ? 3 : 2);
                return block;

            case PageBlockKind.Text:
                var text = Rich(record.Html, PageBlock.TextMaxLength);
                (block.Html, block.Text) = (text.Html, text.Text);
                return block;

            case PageBlockKind.Callout:
                // PAG-01 (ADR 0074): its text checked as a text block's, and one of the four styles (a tip otherwise).
                var callout = Rich(record.Html, PageBlock.TextMaxLength);
                (block.Html, block.Text) = (callout.Html, callout.Text);
                block.CalloutStyle = record.CalloutStyle is { } style && Enum.IsDefined(style) ? style : CalloutStyle.Tip;
                return block;

            case PageBlockKind.Divider:
                return block;

            case PageBlockKind.Guide when record.Guide is { } guide && run.GuideIds.TryGetValue(guide, out var guideId):
                block.GuideId = guideId;
                return block;

            case PageBlockKind.Video:
                // Only a YouTube or Vimeo ID that their own address form accepts (PAG-02), or an MP4 from the file.
                if (record.VideoProvider is { } provider and not VideoProvider.Upload && record.VideoId is { } videoId
                    && VideoLinks.TryParse(VideoLinks.WatchUrl(provider, videoId), out var parsed, out var id) && parsed == provider)
                {
                    (block.VideoProvider, block.VideoId) = (parsed, id);
                }
                else if (StoredFileOf(run, record, PageBlockKind.Video) is { } video)
                {
                    block.VideoProvider = VideoProvider.Upload;
                    SetFile(block, video, "video/mp4");
                }

                block.Text = CleanName(record.Text, PageBlock.CaptionMaxLength) ?? string.Empty;
                return block;

            case PageBlockKind.Image:
                if (StoredFileOf(run, record, PageBlockKind.Image) is { } image)
                {
                    SetFile(block, image, "image/webp");
                }

                block.Text = CleanName(record.Text, PageBlock.CaptionMaxLength) ?? string.Empty;
                return block;

            case PageBlockKind.File:
                if (StoredFileOf(run, record, PageBlockKind.File) is { } file)
                {
                    SetFile(block, file, "application/octet-stream");
                    block.FileName = PageService.CleanFileName(record.FileName);
                }

                block.Text = CleanName(record.Text, PageBlock.CaptionMaxLength) ?? string.Empty;
                return block;

            default:
                return null;
        }
    }

    private static StoredPageFile? StoredFileOf(ImportRun run, PageBlockRecord record, PageBlockKind kind) =>
        record.File is { } path ? run.PageFiles.GetValueOrDefault((path, kind)) : null;

    private static void SetFile(PageBlock block, StoredPageFile file, string contentType)
    {
        (block.FileKey, block.ContentType, block.FileSize) = (file.Key, contentType, file.Size);
        (block.Width, block.Height) = (file.Width, file.Height);
    }

    private Step StepOf(ImportRun run, Guide guide, StepRecord record, int index)
    {
        var step = new Step
        {
            GuideId = guide.Id,
            SortOrder = index,
            Kind = Enum.IsDefined(record.Kind) ? record.Kind : StepKind.Step,
            ActionType = Enum.IsDefined(record.Action) ? record.Action : StepActionType.Manual,
            CreatedUtc = Past(record.CreatedUtc),
            UpdatedUtc = Past(record.UpdatedUtc),
        };

        if (step.Kind == StepKind.Section)
        {
            var title = string.Join(' ', sanitizer.Sanitize(Shorten(record.InstructionHtml, Step.InstructionMaxLength * 4)).Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var heading = sanitizer.Sanitize(RichTextSanitizer.Paragraph(title.Length == 0 ? l["Section"].Value : Shorten(title, Step.SectionTitleMaxLength)));
            step.InstructionHtml = heading.Html;
            step.InstructionText = heading.Text;
            return step;
        }

        // EDT-07 (ADR 0077): a step's text may hold callouts; a callout's may not.
        var instruction = Rich(record.InstructionHtml, Step.InstructionMaxLength, callouts: step.Kind == StepKind.Step);
        step.InstructionHtml = instruction.Html;
        step.InstructionText = instruction.Text;
        if (step.Kind == StepKind.Callout)
        {
            // EDT-07: a callout is its text and style only.
            step.CalloutStyle = record.CalloutStyle is { } style && Enum.IsDefined(style) ? style : CalloutStyle.Tip;
            return step;
        }

        step.PageUrl = record.PageUrl is { Length: <= Step.PageUrlMaxLength } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? url : null;
        step.PageTitle = record.PageTitle is { } pageTitle ? Shorten(WithoutControls(pageTitle), Step.PageTitleMaxLength) : null;
        step.TypedValue = record.TypedValue is { } typed ? Shorten(typed, Step.TypedValueMaxLength) : null;
        step.TargetJson = record.Target is { ValueKind: JsonValueKind.Object } target && target.GetRawText() is { Length: <= Step.TargetJsonMaxLength } raw ? raw : null;
        step.NeedsReview = record.NeedsReview;

        if (record.Image is not { } image || !run.Stored.TryGetValue(image.Path, out var stored) || stored is null)
        {
            return step;
        }

        // The layers hide what was blurred: a screenshot whose layers cannot be read is left out, never shown bare.
        string? view = null;
        if (record.View is { } layers)
        {
            if (!StepView.TryParse(layers.GetRawText(), out var parsed) || parsed.Normalize(stored.Width, stored.Height).ToJson() is not { Length: <= Step.ViewJsonMaxLength } json)
            {
                run.Notes.Add($"A screenshot of \"{guide.Title}\" was left out: its blur and highlight layers could not be read.");
                return step;
            }

            view = json;
        }

        step.ImageBlobKey = stored.Key;
        step.ImageWidth = stored.Width;
        step.ImageHeight = stored.Height;
        step.ViewJson = view;
        step.FlattenDueUtc = record.FlattenDueUtc;
        step.ImageFlattenedUtc = record.FlattenedUtc;
        run.ImagesUsed.Add(stored.Key);
        if (run.Policy == OriginalsPolicy.KeepForAdmins && record.Original is { } original && run.Stored.TryGetValue(original, out var kept) && kept is not null)
        {
            step.OriginalBlobKey = kept.Key;
            run.ImagesUsed.Add(kept.Key);
        }

        return step;
    }

    /// <summary>
    /// Comments, thread by thread. Mentions point at the matched people, or become plain text. A comment by someone
    /// not matched is kept, attributed to the importing person and starting with its author's name in bold.
    /// </summary>
    private void AddComments(ImportRun run, Guide guide, IReadOnlyList<CommentRecord> records, Dictionary<Guid, Guid> steps)
    {
        var ids = new Dictionary<Guid, Guid>();
        var roots = new HashSet<Guid>();
        foreach (var record in records.DistinctBy(c => c.Id).OrderBy(c => c.Thread is null ? 0 : 1))
        {
            Guid? thread = record.Thread is { } t && ids.TryGetValue(t, out var root) && roots.Contains(root) ? root : null;
            var matched = run.Accounts.TryGetValue(record.Author, out var author);
            var body = record.DeletedUtc is not null ? string.Empty : MarkdownLite.RemapMentions(record.Body ?? string.Empty, id => run.Accounts.TryGetValue(id, out var to) ? to : null);
            if (!matched)
            {
                run.Unmatched(record.Author).Comments++;
                if (body.Length > 0)
                {
                    body = $"**{AuthorName(run.NameOf(record.Author))}:** " + body;
                }
            }

            var comment = new Comment
            {
                WorkspaceId = run.WorkspaceId,
                ItemType = ItemType.Guide,
                ItemId = guide.Id,
                StepId = record.Step is { } s && steps.TryGetValue(s, out var step) ? step : null,
                ThreadId = thread,
                AuthorId = matched ? author : run.Importer.Id,
                Body = Shorten(body, Comment.BodyMaxLength),
                CreatedUtc = Past(record.CreatedUtc),
                EditedUtc = record.EditedUtc is { } edited ? Past(edited) : null,
                DeletedUtc = record.DeletedUtc is { } deleted ? Past(deleted) : null,
                DeletedById = record.DeletedUtc is null ? null : MappedOrImporter(run, record.DeletedBy),
                ResolvedUtc = thread is null && record.ResolvedUtc is { } resolved ? Past(resolved) : null,
                ResolvedById = thread is null && record.ResolvedUtc is not null ? MappedOrImporter(run, record.ResolvedBy) : null,
            };
            db.Comments.Add(comment);
            ids[record.Id] = comment.Id;
            if (thread is null)
            {
                roots.Add(comment.Id);
            }

            foreach (var mentioned in MarkdownLite.MentionedUserIds(comment.Body))
            {
                db.CommentMentions.Add(new CommentMention { CommentId = comment.Id, UserId = mentioned });
            }

            run.CommentsAdded++;
        }
    }

    private void AddGrants(ImportRun run, ItemType type, Guid itemId, IReadOnlyList<GrantRecord> grants)
    {
        foreach (var grant in grants)
        {
            if (!Enum.IsDefined(grant.Level) || grant.Level == AccessLevel.None)
            {
                continue;
            }

            if (grant.Team is { } team && grant.Person is null)
            {
                if (run.Teams.TryGetValue(team, out var teamId))
                {
                    AddGrant(run, type, itemId, PrincipalType.Team, teamId, grant.Level);
                }
            }
            else if (grant.Person is { } person && grant.Team is null)
            {
                if (!run.Accounts.TryGetValue(person, out var userId))
                {
                    run.Unmatched(person).Grants++;
                }
                else if (run.Roles.ContainsKey(userId))
                {
                    AddGrant(run, type, itemId, PrincipalType.User, userId, grant.Level);
                }
            }
        }
    }

    /// <summary>One grant per item and person or team (a unique index): the highest level given wins.</summary>
    private void AddGrant(ImportRun run, ItemType type, Guid itemId, PrincipalType principalType, Guid principalId, AccessLevel level)
    {
        if (run.Grants.TryGetValue((itemId, principalId), out var existing))
        {
            if (existing.Level < level)
            {
                existing.Level = level;
            }

            return;
        }

        var grant = new Grant
        {
            WorkspaceId = run.WorkspaceId,
            ItemType = type,
            ItemId = itemId,
            PrincipalType = principalType,
            PrincipalId = principalId,
            Level = level,
            CreatedByUserId = run.Importer.Id,
            CreatedUtc = Now,
        };
        db.Grants.Add(grant);
        run.Grants[(itemId, principalId)] = grant;
        run.GrantsAdded++;
    }

    private void AddTags(ImportRun run, ItemType type, Guid itemId, IReadOnlyList<Guid> tags)
    {
        foreach (var tagId in tags.Select(t => run.Tags.TryGetValue(t, out var id) ? id : (Guid?)null).OfType<Guid>().Distinct())
        {
            db.ItemTags.Add(new ItemTag { TagId = tagId, ItemType = type, ItemId = itemId });
        }
    }

    /// <summary>
    /// A guide's or page's owner here: the matched person if they may own content here (Editor or above), else the
    /// importer.
    /// </summary>
    private static Guid OwnerOf(ImportRun run, Guid person, bool page = false)
    {
        if (run.Accounts.TryGetValue(person, out var userId) && run.Roles.GetValueOrDefault(userId, WorkspaceRole.Guest) >= WorkspaceRole.Editor)
        {
            return userId;
        }

        if (!run.Accounts.ContainsKey(person))
        {
            if (page)
            {
                run.Unmatched(person).Pages++;
            }
            else
            {
                run.Unmatched(person).Guides++;
            }
        }

        return run.Importer.Id;
    }

    private static Guid MappedOrImporter(ImportRun run, Guid? person) =>
        person is { } id && run.Accounts.TryGetValue(id, out var userId) ? userId : run.Importer.Id;

    /// <summary>Where a guide whose folder is not in the file goes: a Restricted folder made for them once.</summary>
    private Folder OrphanFolder(ImportRun run)
    {
        if (run.Orphans is null)
        {
            run.Orphans = NewFolder(run, null, l["Imported guides without a folder"].Value, restricted: true, Now);
            run.Notes.Add("Some guides named a folder that is not in the file; they are in \"" + run.Orphans.Name + "\".");
        }

        return run.Orphans;
    }

    /// <summary>The importing person: an account here that has not been erased.</summary>
    private async Task<(Guid Id, string Name)> FindImporterAsync(string email, CancellationToken cancellationToken)
    {
        var normalized = normalizer.NormalizeEmail(email.Trim());
        var user = await db.Users.AsNoTracking()
            .Where(u => u.NormalizedEmail == normalized && u.ErasedUtc == null)
            .Select(u => new { u.Id, u.DisplayName })
            .SingleOrDefaultAsync(cancellationToken);
        return user is null
            ? throw new InvalidOperationException($"There is no account with the address {email.Trim()} on this server.")
            : (user.Id, user.DisplayName);
    }

    /// <summary>
    /// C15: the file's people who have an account here with the same, verified, email address (and, for an existing
    /// workspace, a membership of it), by their ID in the file.
    /// </summary>
    private async Task<Dictionary<Guid, Guid>> MatchPeopleAsync(WorkspaceManifest manifest, Guid? workspaceId, CancellationToken cancellationToken)
    {
        var emails = manifest.People
            .Where(p => p.Email is { Length: > 0 and <= Invitation.EmailMaxLength })
            .Select(p => (Person: p.Id, Email: normalizer.NormalizeEmail(p.Email!.Trim())))
            .ToList();
        var wanted = emails.Select(e => e.Email).Distinct().ToList();
        var users = await db.Users.AsNoTracking()
            .Where(u => u.NormalizedEmail != null && wanted.Contains(u.NormalizedEmail) && u.EmailConfirmed && u.ErasedUtc == null)
            .Where(u => workspaceId == null || db.WorkspaceMembers.IgnoreQueryFilters().Any(m => m.WorkspaceId == workspaceId && m.UserId == u.Id))
            .Select(u => new { u.Id, u.NormalizedEmail })
            .ToDictionaryAsync(u => u.NormalizedEmail!, u => u.Id, cancellationToken);
        var matched = new Dictionary<Guid, Guid>();
        foreach (var (person, email) in emails)
        {
            if (users.TryGetValue(email, out var userId))
            {
                matched.TryAdd(person, userId);
            }
        }

        return matched;
    }

    /// <summary>
    /// Every screenshot and original the guides name, read once each, decoded and encoded again, and stored by
    /// content (ADR 0027). Originals are read only if the workspace keeps them. A file missing or not an image is
    /// noted, and the steps that show it lose their screenshot.
    /// </summary>
    private async Task<Dictionary<string, StoredImage?>> StoreImagesAsync(ZipArchive zip, WorkspaceManifest manifest, bool keepOriginals, List<string> notes, CancellationToken cancellationToken)
    {
        var stored = new Dictionary<string, StoredImage?>(StringComparer.Ordinal);
        var unreadable = 0;
        foreach (var path in manifest.Guides)
        {
            var guide = await ReadGuideAsync(zip, path, null, cancellationToken);
            foreach (var step in guide?.Steps ?? [])
            {
                foreach (var file in new[] { step.Image?.Path, keepOriginals ? step.Original : null })
                {
                    if (file is null || stored.ContainsKey(file))
                    {
                        continue;
                    }

                    var image = await ReadImageAsync(zip, file, RecordingService.ScreenshotOptions, cancellationToken);
                    stored[file] = image is null ? null : new StoredImage(await content.StoreAsync(image.Data, image.Extension, cancellationToken), image.Width, image.Height);
                    unreadable += image is null ? 1 : 0;
                }
            }
        }

        if (unreadable > 0)
        {
            notes.Add($"{unreadable} image files were missing or not images; the steps that showed them have no screenshot.");
        }

        return stored;
    }

    /// <summary>
    /// PAG-02 (ADR 0059): every file the pages name, read once for each kind of block that shows it: images decoded and
    /// encoded again, videos only if they are MP4, other files as they are, each no larger than a page may hold here. A
    /// file missing, too large or not of its kind is noted, and the blocks that showed it have no file.
    /// </summary>
    private async Task<Dictionary<(string Path, PageBlockKind Kind), StoredPageFile?>> StorePageFilesAsync(ZipArchive zip, WorkspaceManifest manifest, List<string> notes, CancellationToken cancellationToken)
    {
        var stored = new Dictionary<(string Path, PageBlockKind Kind), StoredPageFile?>();
        var unusable = 0;
        foreach (var path in manifest.Pages)
        {
            var page = await ReadPageAsync(zip, path, null, cancellationToken);
            foreach (var block in page?.Blocks ?? [])
            {
                if (block.File is not { } file || block.Kind is not (PageBlockKind.Image or PageBlockKind.Video or PageBlockKind.File) || stored.ContainsKey((file, block.Kind)))
                {
                    continue;
                }

                var result = await StorePageFileAsync(zip, file, block.Kind, cancellationToken);
                stored[(file, block.Kind)] = result;
                unusable += result is null ? 1 : 0;
            }
        }

        if (unusable > 0)
        {
            notes.Add($"{unusable} files on pages were missing, too large or not of their kind; the blocks that showed them have no file.");
        }

        return stored;
    }

    private async Task<StoredPageFile?> StorePageFileAsync(ZipArchive zip, string path, PageBlockKind kind, CancellationToken cancellationToken)
    {
        var limit = kind switch
        {
            PageBlockKind.Image => WorkspaceArchive.MaxFileBytes,
            PageBlockKind.Video => pageOptions.Value.MaxVideoBytes,
            _ => pageOptions.Value.MaxFileBytes,
        };
        if (!WorkspaceArchive.IsFilePath(path) || zip.GetEntry(path) is not { } entry || entry.Length > limit)
        {
            return null;
        }

        try
        {
            using var data = await ReadLimitedAsync(entry, limit, cancellationToken);
            if (kind == PageBlockKind.Image)
            {
                var image = await images.ProcessAsync(data, new ImageProcessingOptions { Quality = 90 }, cancellationToken);
                return new StoredPageFile(await content.StoreAsync(image.Data, image.Extension, cancellationToken), image.Data.Length, image.Width, image.Height);
            }

            var bytes = data.ToArray();
            if (kind == PageBlockKind.Video && !PageService.IsMp4(bytes))
            {
                return null;
            }

            return new StoredPageFile(await content.StoreAsync(bytes, kind == PageBlockKind.Video ? "mp4" : "bin", cancellationToken), bytes.Length, null, null);
        }
        catch (Exception ex) when (ex is InvalidImageException or InvalidDataException)
        {
            return null;
        }
    }

    private async Task<ProcessedImage?> ProcessLogoAsync(ZipArchive zip, string path, List<string> notes, CancellationToken cancellationToken)
    {
        var logo = await ReadImageAsync(zip, path, LogoOptions, cancellationToken);
        if (logo is null)
        {
            notes.Add("The workspace's logo could not be read; it was left out.");
        }

        return logo;
    }

    private async Task SetLogoAsync(Guid workspaceId, ProcessedImage logo, CancellationToken cancellationToken)
    {
        var key = BlobKeys.New("logos", workspaceId, logo.Extension);
        using (var data = new MemoryStream(logo.Data, writable: false))
        {
            await blobs.PutAsync(key, data, cancellationToken);
        }

        await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.LogoBlobKey, key), cancellationToken);
    }

    private async Task<ProcessedImage?> ReadImageAsync(ZipArchive zip, string path, ImageProcessingOptions options, CancellationToken cancellationToken)
    {
        if (!WorkspaceArchive.IsFilePath(path) || zip.GetEntry(path) is not { } entry || entry.Length > WorkspaceArchive.MaxFileBytes)
        {
            return null;
        }

        try
        {
            using var data = await ReadLimitedAsync(entry, WorkspaceArchive.MaxFileBytes, cancellationToken);
            return await images.ProcessAsync(data, options, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidImageException or InvalidDataException)
        {
            return null;
        }
    }

    private static async Task<GuideRecord?> ReadGuideAsync(ZipArchive zip, string path, List<string>? notes, CancellationToken cancellationToken)
    {
        try
        {
            if (zip.GetEntry(path) is not { } entry)
            {
                notes?.Add($"{path} is listed but not in the file; that guide was left out.");
                return null;
            }

            using var data = await ReadLimitedAsync(entry, WorkspaceArchive.MaxGuideBytes, cancellationToken);
            return await JsonSerializer.DeserializeAsync<GuideRecord>(data, WorkspaceArchive.Json, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            notes?.Add($"{path} could not be read ({ex.Message}); that guide was left out.");
            return null;
        }
    }

    private static async Task<PageRecord?> ReadPageAsync(ZipArchive zip, string path, List<string>? notes, CancellationToken cancellationToken)
    {
        try
        {
            if (zip.GetEntry(path) is not { } entry)
            {
                notes?.Add($"{path} is listed but not in the file; that page was left out.");
                return null;
            }

            using var data = await ReadLimitedAsync(entry, WorkspaceArchive.MaxPageBytes, cancellationToken);
            return await JsonSerializer.DeserializeAsync<PageRecord>(data, WorkspaceArchive.Json, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            notes?.Add($"{path} could not be read ({ex.Message}); that page was left out.");
            return null;
        }
    }

    private static async Task<WorkspaceManifest> ReadManifestAsync(ZipArchive zip, CancellationToken cancellationToken)
    {
        WorkspaceManifest? manifest;
        try
        {
            var entry = zip.GetEntry(WorkspaceArchive.ManifestEntry) ?? throw new InvalidOperationException("This is not a Nabu workspace file: it has no workspace.json.");
            using var data = await ReadLimitedAsync(entry, WorkspaceArchive.MaxManifestBytes, cancellationToken);
            manifest = await JsonSerializer.DeserializeAsync<WorkspaceManifest>(data, WorkspaceArchive.Json, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new InvalidOperationException("The file's workspace.json cannot be read: " + ex.Message, ex);
        }

        if (manifest is null || manifest.Format != WorkspaceArchive.Format)
        {
            throw new InvalidOperationException("This is not a Nabu workspace file.");
        }

        if (manifest.SchemaVersion is < 1 or > WorkspaceArchive.SchemaVersion)
        {
            throw new InvalidOperationException($"The file is in version {manifest.SchemaVersion} of the format, which this Nabu cannot read: upgrade Nabu first.");
        }

        if (manifest.Guides.Count > WorkspaceArchive.MaxGuides || manifest.Guides.Any(p => !WorkspaceArchive.IsGuidePath(p)))
        {
            throw new InvalidOperationException("The file's list of guides is not valid.");
        }

        if (manifest.Pages.Count > WorkspaceArchive.MaxPages || manifest.Pages.Any(p => !WorkspaceArchive.IsPagePath(p)))
        {
            throw new InvalidOperationException("The file's list of pages is not valid.");
        }

        return manifest;
    }

    /// <summary>An entry's bytes, refusing more than <paramref name="limit"/> whatever the archive says its size is.</summary>
    private static async Task<MemoryStream> ReadLimitedAsync(ZipArchiveEntry entry, long limit, CancellationToken cancellationToken)
    {
        if (entry.Length > limit)
        {
            throw new InvalidDataException($"{entry.FullName} is larger than {limit:N0} bytes.");
        }

        var copy = new MemoryStream();
        await using var source = entry.Open();
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (copy.Length + read > limit)
            {
                await copy.DisposeAsync();
                throw new InvalidDataException($"{entry.FullName} is larger than {limit:N0} bytes.");
            }

            await copy.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        copy.Position = 0;
        return copy;
    }

    private static ZipArchive Open(Stream file)
    {
        try
        {
            return new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("This is not a Nabu workspace file: it is not a zip archive.", ex);
        }
    }

    /// <summary>The file's workspace settings, each checked; an unknown or out-of-range value is the default.</summary>
    private static Workspace Settings(WorkspaceSettingsRecord settings)
    {
        var defaults = new Workspace();
        var redaction = settings.Redaction is { ValueKind: JsonValueKind.Object } json ? RedactionSettings.Parse(json.GetRawText()) : RedactionSettings.Default;
        var redactionJson = redaction == RedactionSettings.Default ? null : redaction.ToJson();
        return new Workspace
        {
            DefaultLinkAccess = Enum.IsDefined(settings.DefaultLinkAccess) ? settings.DefaultLinkAccess : defaults.DefaultLinkAccess,
            AllowPublicLinks = settings.AllowPublicLinks,
            AllowGuests = settings.AllowGuests,
            RequirePublicLinkPassword = settings.RequirePublicLinkPassword,
            MaxLinkExpiryDays = LinkPolicy.IsValidMaxExpiryDays(settings.MaxLinkExpiryDays) ? settings.MaxLinkExpiryDays : null,
            TrashRetentionDays = settings.TrashRetentionDays is { } days and >= Workspace.MinTrashRetentionDays and <= Workspace.MaxTrashRetentionDays ? days : null,
            AutoZoom = settings.AutoZoom,
            RequireTwoFactor = settings.RequireTwoFactor,
            OriginalsPolicy = Enum.IsDefined(settings.OriginalsPolicy) ? settings.OriginalsPolicy : defaults.OriginalsPolicy,
            RedactionReviewDays = RedactionChecks.IsReviewDays(settings.RedactionReviewDays) ? settings.RedactionReviewDays : defaults.RedactionReviewDays,
            RedactionSettingsJson = redactionJson is { Length: <= Workspace.RedactionSettingsJsonMaxLength } ? redactionJson : null,

            // SHR-06 and BRD-02: as the settings page checks them; a list with any site that is not one keeps none.
            EmbedOrigins = EmbedSites.Parse(string.Join('\n', settings.EmbedSites ?? [])) is { Count: > 0 and <= EmbedSites.Max } sites
                && string.Join('\n', sites) is { Length: <= Workspace.EmbedOriginsMaxLength } origins ? origins : null,
            BrandColour = Branding.NormaliseColour(settings.BrandColour, out var validColour) is { } colour && validColour ? colour : null,
            ExportFooter = Branding.NormaliseFooter(settings.ExportFooter) is { Length: <= Branding.FooterMaxLength } footer ? footer : null,
            ShowNabuCredit = settings.ShowNabuCredit,
        };
    }

    /// <summary>
    /// Rich text through the sanitiser (SEC-14), with the callouts a step's text may hold when
    /// <paramref name="callouts"/> (EDT-07); text too long for its column is kept as plain text, shortened.
    /// </summary>
    private RichText Rich(string? html, int maxText, bool callouts = false)
    {
        var source = Shorten(html ?? string.Empty, maxText * 4);
        var rich = callouts ? sanitizer.SanitizeStep(source) : sanitizer.Sanitize(source);
        if (rich.Html.Length <= maxText * 2 && rich.Text.Length <= maxText)
        {
            return rich;
        }

        // Escaping makes a character at most six long; a third of the limit always fits.
        return sanitizer.Sanitize(RichTextSanitizer.Paragraph(Shorten(rich.Text, maxText / 3)));
    }

    /// <summary>A name with its spaces collapsed and no control characters, shortened to fit; null when nothing is left.</summary>
    private static string? CleanName(string? name, int maxLength)
    {
        var clean = string.Join(' ', WithoutControls(name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length == 0 ? null : Shorten(clean, maxLength).TrimEnd();
    }

    private static string Unique(string name, int maxLength, HashSet<string> taken)
    {
        if (!taken.Contains(name))
        {
            return name;
        }

        for (var n = 2; ; n++)
        {
            var suffix = $" ({n})";
            var candidate = Shorten(name, maxLength - suffix.Length).TrimEnd() + suffix;
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>A name to put in bold in a comment: Markdown-lite's own characters taken out, so it stays plain text.</summary>
    private static string AuthorName(string name)
    {
        var plain = new string([.. WithoutControls(name).Where(c => c is not ('*' or '_' or '`' or '[' or ']' or '(' or ')' or '@'))]).Trim();
        return plain.Length == 0 ? "?" : Shorten(plain, 100);
    }

    private static string WithoutControls(string text) => text.Any(char.IsControl) ? new string([.. text.Select(c => char.IsControl(c) ? ' ' : c)]) : text;

    private static string Shorten(string text, int maxLength) => text.Length <= maxLength ? text : text[..maxLength];

    /// <summary>A time from the file, which cannot be in the future (or unset): such a time is now.</summary>
    private DateTime Past(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return utc == default || utc > Now ? Now : utc;
    }

    private sealed record StoredImage(string Key, int Width, int Height);

    /// <summary>A file of a page as this server stored it.</summary>
    private sealed record StoredPageFile(string Key, long Size, int? Width, int? Height);

    /// <summary>The state of one attempt at the transaction: maps from the file's IDs to the new ones, and the counts.</summary>
    private sealed class ImportRun(
        WorkspaceManifest manifest,
        (Guid Id, string Name) importer,
        Workspace? target,
        Dictionary<Guid, Guid> accounts,
        Dictionary<string, StoredImage?> stored,
        List<string> notes)
    {
        private readonly Dictionary<Guid, UnmatchedCounts> _unmatched = [];

        private readonly Dictionary<Guid, PersonRecord> _people = manifest.People.DistinctBy(p => p.Id).ToDictionary(p => p.Id);

        public WorkspaceManifest Manifest { get; } = manifest;

        public (Guid Id, string Name) Importer { get; } = importer;

        public Workspace? Target { get; } = target;

        public Dictionary<Guid, Guid> Accounts { get; } = accounts;

        public Dictionary<string, StoredImage?> Stored { get; } = stored;

        /// <summary>PAG-02: the pages' files as stored here, by their path in the file and the kind of block showing them.</summary>
        public IReadOnlyDictionary<(string Path, PageBlockKind Kind), StoredPageFile?> PageFiles { get; init; } = new Dictionary<(string Path, PageBlockKind Kind), StoredPageFile?>();

        /// <summary>The new IDs of the file's guides, for the pages that show them.</summary>
        public Dictionary<Guid, Guid> GuideIds { get; } = [];

        public List<string> Notes { get; } = notes;

        public Guid WorkspaceId { get; set; }

        public OriginalsPolicy Policy { get; set; }

        /// <summary>The roles of the workspace's active members, by user ID.</summary>
        public Dictionary<Guid, WorkspaceRole> Roles { get; } = [];

        public HashSet<Guid> Deactivated { get; } = [];

        public Dictionary<Guid, Guid> Teams { get; } = [];

        public Dictionary<Guid, Guid> Tags { get; } = [];

        public Dictionary<Guid, Folder> Folders { get; } = [];

        public Dictionary<(Guid Item, Guid Principal), Grant> Grants { get; } = [];

        public HashSet<string> ImagesUsed { get; } = new(StringComparer.Ordinal);

        public Folder? Wrapper { get; set; }

        public Folder? Orphans { get; set; }

        public int MembersAdded { get; set; }

        public int FoldersAdded { get; set; }

        public int GuidesAdded { get; set; }

        public int PagesAdded { get; set; }

        public int StepsAdded { get; set; }

        public int CommentsAdded { get; set; }

        public int GrantsAdded { get; set; }

        public string NameOf(Guid person) => _people.GetValueOrDefault(person)?.Name is { Length: > 0 } name ? name : "?";

        public UnmatchedCounts Unmatched(Guid person)
        {
            if (!_unmatched.TryGetValue(person, out var counts))
            {
                counts = new UnmatchedCounts();
                _unmatched[person] = counts;
            }

            return counts;
        }

        public IReadOnlyList<UnmatchedPerson> UnmatchedPeople() =>
            [.. _unmatched.Select(u => new UnmatchedPerson(NameOf(u.Key), _people.GetValueOrDefault(u.Key)?.Email, u.Value.Guides, u.Value.Grants, u.Value.Comments, u.Value.Pages))
                .OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private sealed class UnmatchedCounts
    {
        public int Guides { get; set; }

        public int Pages { get; set; }

        public int Grants { get; set; }

        public int Comments { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workspace file imported into workspace {WorkspaceId}: {Guides} guides; {Unmatched} people not found.")]
    private partial void LogImported(Guid workspaceId, int guides, int unmatched);
}
