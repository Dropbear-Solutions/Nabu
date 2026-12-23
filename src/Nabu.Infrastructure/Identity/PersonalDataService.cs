using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Comments;
using Nabu.Core.Common;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Audit;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.OpenId;
using OpenIddict.Abstractions;

namespace Nabu.Infrastructure.Identity;

/// <summary>ADM-09: why a person's data cannot be erased yet, each as a sentence to show.</summary>
public sealed record ErasureCheck(IReadOnlyList<string> Blockers)
{
    public bool CanErase => Blockers.Count == 0;
}

/// <summary>
/// ADM-09 (ADR 0044): a person's own data. <see cref="ExportAsync(Guid, Stream, CancellationToken)"/> writes everything
/// Nabu holds about them as a zip of JSON and their own files (ADR 0075), for them, for an Owner or Admin of the only
/// workspace they belong to, or for the server's operator; <see cref="EraseAsync"/> anonymises the account, which stays
/// because guides, grants, comments and the audit log refer to it, and deletes everything that is only theirs. A
/// person must not own guides or folders when erased: deactivating them first hands those to someone else (ADR 0035).
/// </summary>
public sealed partial class PersonalDataService(
    NabuDbContext db,
    AuditDbContext audit,
    IOptions<AuditOptions> auditOptions,
    IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens,
    IDomainEvents events,
    ISignInsEnded signIns,
    IBlobStore blobs,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<PersonalDataService> logger)
{
    public const int FormatVersion = 1;

    /// <summary>The JSON document in the zip <see cref="ExportAsync(Guid, Stream, CancellationToken)"/> writes.</summary>
    public const string DataFileName = "personal-data.json";

    /// <summary>What an erased person's mentions in other people's comments become.</summary>
    public const string ErasedMention = "@Deleted user";

    private static readonly JsonWriterOptions Indented = new() { Indented = true };

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The name an erased person's account is left with: no part of who they were, but the start of their ID.</summary>
    public static string ErasedName(Guid userId) => "Deleted user #" + userId.ToString("N")[..8];

    /// <summary>The person downloads their own data (see the other overload).</summary>
    public Task ExportAsync(Guid userId, Stream output, CancellationToken cancellationToken) =>
        ExportAsync(userId, output, userId, UserDataExported.ByThemselves, workspaceId: null, cancellationToken);

    /// <summary>
    /// Writes everything Nabu holds about the person as a zip, and audits the download (ADR 0075): the JSON document
    /// (<see cref="DataFileName"/>), their avatar, and the screenshots they uploaded in recordings that never became
    /// guides. Those are the files that are only theirs, the ones erasing them deletes; screenshots in guides and files
    /// on pages belong to the workspace's content and leave it with the guide or the workspace's export.
    /// <paramref name="actorUserId"/> is who downloads it (null for the operator), <paramref name="by"/> one of the
    /// <see cref="UserDataExported"/> constants, and <paramref name="workspaceId"/> the workspace whose admin downloads
    /// it, whose audit log then shows the download.
    /// </summary>
    public async Task ExportAsync(Guid userId, Stream output, Guid? actorUserId, string by, Guid? workspaceId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanSeek)
        {
            // A zip written to a stream that cannot seek (a response, the standard output) makes synchronous writes,
            // which a response refuses; it is written to a temporary file first, which also means a failure sends no
            // half-written zip.
            await using var buffer = new FileStream(
                Path.Combine(Path.GetTempPath(), "nabu-my-data-" + Guid.NewGuid().ToString("N") + ".zip"),
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await ExportAsync(userId, buffer, actorUserId, by, workspaceId, cancellationToken);
            buffer.Position = 0;
            await buffer.CopyToAsync(output, cancellationToken);
            return;
        }

        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId, cancellationToken);
        var exportedUtc = Now;
        var files = await OwnFilesAsync(user, exportedUtc, cancellationToken);
        await using (var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken))
        {
            await using (var data = await NewEntry(zip, DataFileName, CompressionLevel.Optimal, exportedUtc).OpenAsync(cancellationToken))
            {
                await WriteDataAsync(user, data, exportedUtc, cancellationToken);
            }

            foreach (var file in files)
            {
                // A file the storage clean-up already removed is left out.
                await using var source = await blobs.OpenReadAsync(file.Key, cancellationToken);
                if (source is null)
                {
                    continue;
                }

                await using var target = await NewEntry(zip, file.Path, CompressionLevel.NoCompression, file.ModifiedUtc).OpenAsync(cancellationToken);
                await source.CopyToAsync(target, cancellationToken);
            }
        }

        // WP-5, ADM-09: the entry names who downloaded the data, which is not always the person it is about.
        await events.PublishAsync(new UserDataExported(userId, by) { ActorUserId = actorUserId, WorkspaceId = workspaceId }, cancellationToken);
    }

    /// <summary>
    /// ADM-09: why an Owner or Admin of <paramref name="workspaceId"/> may not download or erase the person's data, or
    /// null when they may: the person is a member of that workspace (active or deactivated) and of no other, since their
    /// data covers every workspace they belong to. An API key's account has no data of a person.
    /// </summary>
    public async Task<string?> RefuseForWorkspaceAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.IsServiceAccount, u.ErasedUtc }).SingleOrDefaultAsync(cancellationToken);
        var workspaces = await db.WorkspaceMembers.IgnoreQueryFilters().AsNoTracking().Where(m => m.UserId == userId).Select(m => m.WorkspaceId).ToListAsync(cancellationToken);
        if (user is null || user.ErasedUtc is not null || user.IsServiceAccount || !workspaces.Contains(workspaceId))
        {
            return l["That person is not a member of this workspace."].Value;
        }

        return workspaces.Any(w => w != workspaceId)
            ? l["They are a member of another workspace too. The server's operator can download or erase their data."].Value
            : null;
    }

    /// <summary>
    /// The person's own files and where they go in the zip: <c>avatar.webp</c>, and
    /// <c>recordings/{recording id}/step-001.png</c> by the order the extension sent the steps.
    /// </summary>
    private async Task<List<(string Key, string Path, DateTime ModifiedUtc)>> OwnFilesAsync(NabuUser user, DateTime exportedUtc, CancellationToken cancellationToken)
    {
        var files = new List<(string Key, string Path, DateTime ModifiedUtc)>();
        if (user.AvatarBlobKey is { } avatar && BlobKeys.IsValid(avatar))
        {
            files.Add((avatar, "avatar" + Path.GetExtension(avatar), exportedUtc));
        }

        var screenshots = await (from r in db.Recordings
                                 join e in db.RecordingEvents on r.Id equals e.RecordingId
                                 where r.UserId == user.Id && r.GuideId == null && e.ImageBlobKey != null
                                 orderby r.StartedUtc, r.Id, e.Sequence
                                 select new { r.Id, e.Sequence, e.ImageBlobKey, e.ReceivedUtc }).AsNoTracking().ToListAsync(cancellationToken);
        foreach (var screenshot in screenshots.Where(s => BlobKeys.IsValid(s.ImageBlobKey)))
        {
            var path = string.Create(CultureInfo.InvariantCulture, $"recordings/{screenshot.Id}/step-{screenshot.Sequence:D3}{Path.GetExtension(screenshot.ImageBlobKey)}");
            files.Add((screenshot.ImageBlobKey!, path, DateTime.SpecifyKind(screenshot.ReceivedUtc, DateTimeKind.Utc)));
        }

        return files;
    }

    private static ZipArchiveEntry NewEntry(ZipArchive zip, string path, CompressionLevel compression, DateTime modifiedUtc)
    {
        var entry = zip.CreateEntry(path, compression);
        entry.LastWriteTime = new DateTimeOffset(DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc));
        return entry;
    }

    /// <summary>The JSON document: everything Nabu holds about the person, as it was before the export became a zip.</summary>
    private async Task WriteDataAsync(NabuUser user, Stream output, DateTime exportedUtc, CancellationToken cancellationToken)
    {
        var userId = user.Id;
        await using var json = new Utf8JsonWriter(output, Indented);
        json.WriteStartObject();
        json.WriteString("format", "nabu-personal-data");
        json.WriteNumber("version", FormatVersion);
        json.WriteString("exportedUtc", exportedUtc);

        json.WriteStartObject("profile");
        json.WriteString("id", user.Id);
        json.WriteString("displayName", user.DisplayName);
        json.WriteString("email", user.Email);
        json.WriteBoolean("emailConfirmed", user.EmailConfirmed);
        json.WriteBoolean("hasPassword", user.PasswordHash is not null);
        json.WriteBoolean("twoFactorEnabled", user.TwoFactorEnabled);
        json.WriteString("culture", user.Culture);
        json.WriteString("timeZone", user.TimeZone);
        json.WriteString("colourMode", user.ColourMode.ToString());
        json.WriteString("createdUtc", user.CreatedUtc);
        json.WriteEndObject();

        var logins = await db.UserLogins.AsNoTracking().Where(x => x.UserId == userId).Select(x => new { x.LoginProvider, x.ProviderDisplayName }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "signInProviders", logins, (w, x) =>
        {
            w.WriteString("provider", x.LoginProvider);
            w.WriteString("name", x.ProviderDisplayName);
        });

        var memberships = await (from m in db.WorkspaceMembers.IgnoreQueryFilters()
                                 join w in db.Workspaces on m.WorkspaceId equals w.Id
                                 where m.UserId == userId
                                 select new { w.Name, m.Role, m.JoinedUtc, m.DeactivatedUtc }).AsNoTracking().ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "workspaces", memberships, (w, x) =>
        {
            w.WriteString("workspace", x.Name);
            w.WriteString("role", x.Role.ToString());
            w.WriteString("joinedUtc", x.JoinedUtc);
            WriteDate(w, "deactivatedUtc", x.DeactivatedUtc);
        });

        var teams = await (from t in db.TeamMembers.AsNoTracking()
                           join team in db.Teams on t.TeamId equals team.Id
                           join w in db.Workspaces on team.WorkspaceId equals w.Id
                           where t.UserId == userId
                           select new { Workspace = w.Name, Team = team.Name }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "teams", teams, (w, x) =>
        {
            w.WriteString("workspace", x.Workspace);
            w.WriteString("team", x.Team);
        });

        var guides = await (from g in db.Guides.IgnoreQueryFilters()
                            join w in db.Workspaces on g.WorkspaceId equals w.Id
                            where g.OwnerId == userId
                            orderby g.CreatedUtc
                            select new { g.Id, Workspace = w.Name, g.Title, g.Status, g.CreatedUtc, g.UpdatedUtc, g.DeletedUtc }).AsNoTracking().ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "guidesOwned", guides, (w, x) =>
        {
            w.WriteString("id", x.Id);
            w.WriteString("workspace", x.Workspace);
            w.WriteString("title", x.Title);
            w.WriteString("status", x.Status.ToString());
            w.WriteString("createdUtc", x.CreatedUtc);
            w.WriteString("updatedUtc", x.UpdatedUtc);
            WriteDate(w, "deletedUtc", x.DeletedUtc);
        });

        // PAG-01 (ADR 0059): the pages they own, with what they wrote on them.
        var pages = await (from p in db.Pages.IgnoreQueryFilters()
                           join w in db.Workspaces on p.WorkspaceId equals w.Id
                           where p.OwnerId == userId
                           orderby p.CreatedUtc
                           select new { p.Id, Workspace = w.Name, p.Title, p.CreatedUtc, p.UpdatedUtc, p.DeletedUtc }).AsNoTracking().ToListAsync(cancellationToken);
        var pageIds = pages.Select(p => p.Id).ToList();
        var pageText = (await db.PageBlocks.AsNoTracking()
                .Where(b => pageIds.Contains(b.PageId) && b.Text != string.Empty)
                .OrderBy(b => b.SortOrder)
                .Select(b => new { b.PageId, b.Text })
                .ToListAsync(cancellationToken))
            .ToLookup(b => b.PageId, b => b.Text);
        await WriteArrayAsync(json, "pagesOwned", pages, (w, x) =>
        {
            w.WriteString("id", x.Id);
            w.WriteString("workspace", x.Workspace);
            w.WriteString("title", x.Title);
            w.WriteStartArray("text");
            foreach (var text in pageText[x.Id])
            {
                w.WriteStringValue(text);
            }

            w.WriteEndArray();
            w.WriteString("createdUtc", x.CreatedUtc);
            w.WriteString("updatedUtc", x.UpdatedUtc);
            WriteDate(w, "deletedUtc", x.DeletedUtc);
        });

        var comments = await db.Comments.AsNoTracking().Where(c => c.AuthorId == userId).OrderBy(c => c.CreatedUtc)
            .Select(c => new { c.Id, c.ItemType, c.ItemId, c.StepId, c.Body, c.CreatedUtc, c.EditedUtc, c.DeletedUtc }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "comments", comments, (w, x) =>
        {
            w.WriteString("id", x.Id);
            w.WriteString("itemType", x.ItemType.ToString());
            w.WriteString("itemId", x.ItemId);
            if (x.StepId is { } step)
            {
                w.WriteString("stepId", step);
            }

            w.WriteString("text", x.Body);
            w.WriteString("createdUtc", x.CreatedUtc);
            WriteDate(w, "editedUtc", x.EditedUtc);
            WriteDate(w, "deletedUtc", x.DeletedUtc);
        });

        var notifications = await db.Notifications.AsNoTracking().Where(n => n.UserId == userId).OrderBy(n => n.CreatedUtc)
            .Select(n => new { n.Type, n.ItemType, n.ItemId, n.CreatedUtc, n.ReadUtc, n.EmailedUtc }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "notifications", notifications, (w, x) =>
        {
            w.WriteString("type", x.Type);
            if (x.ItemId is { } item)
            {
                w.WriteString("itemType", x.ItemType?.ToString());
                w.WriteString("itemId", item);
            }

            w.WriteString("createdUtc", x.CreatedUtc);
            WriteDate(w, "readUtc", x.ReadUtc);
            WriteDate(w, "emailedUtc", x.EmailedUtc);
        });

        // ANL-02 (ADR 0063): the guides they read where the workspace names readers, as long as readings are kept.
        var readings = await db.GuideViews.AsNoTracking().Where(v => v.UserId == userId).OrderBy(v => v.ViewedUtc)
            .Select(v => new { v.GuideId, v.WorkspaceId, v.ViewedUtc, v.Source }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "guidesRead", readings, (w, x) =>
        {
            w.WriteString("guideId", x.GuideId);
            w.WriteString("workspaceId", x.WorkspaceId);
            w.WriteString("viewedUtc", x.ViewedUtc);
            w.WriteString("source", x.Source.ToString());
        });

        // ADR 0074: and the pages, as the guides.
        var pageReadings = await db.PageViews.AsNoTracking().Where(v => v.UserId == userId).OrderBy(v => v.ViewedUtc)
            .Select(v => new { v.PageId, v.WorkspaceId, v.ViewedUtc, v.Source }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "pagesRead", pageReadings, (w, x) =>
        {
            w.WriteString("pageId", x.PageId);
            w.WriteString("workspaceId", x.WorkspaceId);
            w.WriteString("viewedUtc", x.ViewedUtc);
            w.WriteString("source", x.Source.ToString());
        });

        var preferences = await db.NotificationPreferences.AsNoTracking().Where(p => p.UserId == userId).Select(p => new { p.Type, p.Email }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "notificationPreferences", preferences, (w, x) =>
        {
            w.WriteString("type", x.Type);
            w.WriteString("email", x.Email.ToString());
        });

        var sessions = await db.UserSessions.AsNoTracking().Where(s => s.UserId == userId).OrderBy(s => s.CreatedUtc)
            .Select(s => new { s.CreatedUtc, s.LastSeenUtc, s.UserAgent, s.IpAddress }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "signedInDevices", sessions, (w, x) =>
        {
            w.WriteString("createdUtc", x.CreatedUtc);
            w.WriteString("lastSeenUtc", x.LastSeenUtc);
            w.WriteString("browser", x.UserAgent);
            w.WriteString("address", x.IpAddress);
        });

        // SEC-12 (ADR 0038): the browser extensions' and desktop recorder's sign-ins, with the browser and address each came from.
        json.WriteStartArray("signedInExtensions");
        await foreach (var authorization in authorizations.FindBySubjectAsync(userId.ToString(), cancellationToken))
        {
            var properties = await authorizations.GetPropertiesAsync(authorization, cancellationToken);
            json.WriteStartObject();
            WriteDate(json, "createdUtc", (await authorizations.GetCreationDateAsync(authorization, cancellationToken))?.UtcDateTime);
            json.WriteString("status", await authorizations.GetStatusAsync(authorization, cancellationToken));
            json.WriteString("browser", SignInDevice.Read(properties, SignInDevice.UserAgentProperty));
            json.WriteString("address", SignInDevice.Read(properties, SignInDevice.AddressProperty));
            json.WriteEndObject();
        }

        json.WriteEndArray();

        var apiTokens = await db.ApiTokens.AsNoTracking().Where(t => t.UserId == userId).OrderBy(t => t.CreatedUtc)
            .Select(t => new { t.Name, t.Kind, t.Prefix, t.Scopes, t.CreatedUtc, t.ExpiresUtc, t.LastUsedUtc, t.RevokedUtc }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "tokens", apiTokens, (w, x) =>
        {
            w.WriteString("name", x.Name);
            w.WriteString("kind", x.Kind.ToString());
            w.WriteString("prefix", x.Prefix);
            w.WriteString("scopes", x.Scopes);
            w.WriteString("createdUtc", x.CreatedUtc);
            WriteDate(w, "expiresUtc", x.ExpiresUtc);
            WriteDate(w, "lastUsedUtc", x.LastUsedUtc);
            WriteDate(w, "revokedUtc", x.RevokedUtc);
        });

        var recordings = await db.Recordings.AsNoTracking().Where(r => r.UserId == userId).OrderBy(r => r.StartedUtc)
            .Select(r => new { r.Id, r.StartedUtc, r.Status, r.GuideId }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "recordings", recordings, (w, x) =>
        {
            w.WriteString("id", x.Id);
            w.WriteString("startedUtc", x.StartedUtc);
            w.WriteString("status", x.Status.ToString());
            if (x.GuideId is { } guide)
            {
                w.WriteString("guideId", guide);
            }
        });

        // AI-07 (ADR 0062): the AI calls made for them, and the suggestions they asked for or decided on. The suggested
        // text itself belongs to the workspace's guide, so it is not repeated here.
        var aiUsage = await db.AiUsage.AsNoTracking().Where(u => u.UserId == userId).OrderBy(u => u.Id)
            .Select(u => new { u.WorkspaceId, u.Feature, u.Provider, u.Model, u.InputTokens, u.OutputTokens, u.Succeeded, u.CreatedUtc }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "aiUsage", aiUsage, (w, x) =>
        {
            w.WriteString("workspaceId", x.WorkspaceId);
            w.WriteString("feature", x.Feature.ToString());
            w.WriteString("provider", x.Provider.ToString());
            w.WriteString("model", x.Model);
            w.WriteNumber("inputTokens", x.InputTokens);
            w.WriteNumber("outputTokens", x.OutputTokens);
            w.WriteBoolean("succeeded", x.Succeeded);
            w.WriteString("createdUtc", x.CreatedUtc);
        });

        var aiSuggestions = await db.AiSuggestions.AsNoTracking().Where(x => x.CreatedByUserId == userId || x.DecidedByUserId == userId).OrderBy(x => x.CreatedUtc)
            .Select(x => new { x.Id, x.GuideId, x.Kind, x.Status, Asked = x.CreatedByUserId == userId, Decided = x.DecidedByUserId == userId, x.CreatedUtc, x.DecidedUtc }).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "aiSuggestions", aiSuggestions, (w, x) =>
        {
            w.WriteString("id", x.Id);
            w.WriteString("guideId", x.GuideId);
            w.WriteString("kind", x.Kind.ToString());
            w.WriteString("status", x.Status.ToString());
            w.WriteBoolean("askedForIt", x.Asked);
            w.WriteBoolean("decidedOnIt", x.Decided);
            w.WriteString("createdUtc", x.CreatedUtc);
            WriteDate(w, "decidedUtc", x.DecidedUtc);
        });

        // SEC-20 (ADR 0091): honey traps they triggered, and whether they are blocked for it.
        var incidents = await db.HoneyTrapIncidents.AsNoTracking().Where(i => i.UserId == userId).OrderBy(i => i.OccurredUtc).ToListAsync(cancellationToken);
        await WriteArrayAsync(json, "honeyTraps", incidents, (w, x) =>
        {
            WriteDate(w, "occurredUtc", x.OccurredUtc);
            w.WriteString("trap", x.Trap.ToString());
            w.WriteString("what", x.What);
            w.WriteString("address", x.ClientIp);
            w.WriteString("browser", x.UserAgent);
            w.WriteString("cameFrom", x.Referrer);
            w.WriteString("country", x.Country);
            w.WriteBoolean("accountBlocked", x.UserBlocked);
            w.WriteBoolean("addressBlocked", x.AddressBlocked);
        });
        WriteDate(json, "blockedUtc", await db.AccessBlocks.AsNoTracking().Where(b => b.UserId == userId).Select(b => (DateTime?)b.CreatedUtc).SingleOrDefaultAsync(cancellationToken));

        // The audit entries in which the person acted, with the personal data kept apart from them (ADR 0023); none
        // while the audit log is switched off. Those others made about them follow, apart (ADR 0084).
        json.WriteStartArray("auditEntries");
        long? before = null;
        while (auditOptions.Value.Enabled)
        {
            var page = await audit.AuditEntries.AsNoTracking()
                .Where(e => e.ActorUserId == userId && (before == null || e.Id < before))
                .OrderByDescending(e => e.Id).Take(500).ToListAsync(cancellationToken);
            var messageIds = page.Select(e => e.OutboxMessageId).ToList();
            var personal = await db.AuditPersonalData.AsNoTracking().Where(p => messageIds.Contains(p.OutboxMessageId)).ToDictionaryAsync(p => p.OutboxMessageId, cancellationToken);
            foreach (var entry in page)
            {
                personal.TryGetValue(entry.OutboxMessageId, out var data);
                json.WriteStartObject();
                json.WriteString("occurredUtc", DateTime.SpecifyKind(entry.OccurredUtc, DateTimeKind.Utc));
                json.WriteString("action", entry.Action);
                json.WriteString("targetType", entry.TargetType);
                if (entry.TargetId is { } target)
                {
                    json.WriteString("targetId", target);
                }

                json.WriteString("targetName", data?.TargetName);
                json.WriteString("address", data?.ClientIp);
                json.WriteString("browser", data?.UserAgent);
                json.WriteString("details", entry.DetailsJson);
                json.WriteEndObject();
            }

            if (page.Count < 500)
            {
                break;
            }

            before = page[^1].Id;
        }

        json.WriteEndArray();
        await WriteAuditEntriesAboutAsync(json, userId, cancellationToken);
        json.WriteEndObject();
        await json.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// ADM-09 (ADR 0084): the audit entries about the person that someone else, or Nabu, made: a role changed, removed,
    /// deactivated or signed out by an admin, two-factor sign-in reset by the operator, a sign-in refused. Kept apart from
    /// <c>auditEntries</c>, what they did. Nothing of the other person is written: not who they are (<c>by</c> says only
    /// whether it was a workspace's Owner or Admin, someone else, or Nabu), not their address or browser, and no other
    /// person's ID from the details (<c>receiverUserId</c>). The address and browser are written only for entries no one
    /// is named as making, such as a sign-in refused on their account, or one refused before they had an account under
    /// the address a sign-in provider gave (ADM-04, ADR 0084).
    /// </summary>
    private async Task WriteAuditEntriesAboutAsync(Utf8JsonWriter json, Guid userId, CancellationToken cancellationToken)
    {
        json.WriteStartArray("auditEntriesAboutThem");
        long? before = null;
        var workspaces = new Dictionary<Guid, string>();
        var refused = await SignInsRefusedUnderTheirAddressAsync(userId, cancellationToken);
        while (auditOptions.Value.Enabled)
        {
            var page = await audit.AuditEntries.AsNoTracking()
                .Where(e => ((e.TargetType == "User" && e.TargetId == userId && (e.ActorUserId == null || e.ActorUserId != userId)) || refused.Contains(e.OutboxMessageId)) && (before == null || e.Id < before))
                .OrderByDescending(e => e.Id).Take(500).ToListAsync(cancellationToken);
            var messageIds = page.Where(e => e.ActorUserId == null).Select(e => e.OutboxMessageId).ToList();
            var personal = await db.AuditPersonalData.AsNoTracking().Where(p => messageIds.Contains(p.OutboxMessageId)).ToDictionaryAsync(p => p.OutboxMessageId, cancellationToken);
            var missing = page.Select(e => e.WorkspaceId).OfType<Guid>().Where(id => !workspaces.ContainsKey(id)).Distinct().ToList();
            foreach (var w in await db.Workspaces.AsNoTracking().Where(w => missing.Contains(w.Id)).Select(w => new { w.Id, w.Name }).ToListAsync(cancellationToken))
            {
                workspaces[w.Id] = w.Name;
            }

            foreach (var entry in page)
            {
                json.WriteStartObject();
                json.WriteString("occurredUtc", DateTime.SpecifyKind(entry.OccurredUtc, DateTimeKind.Utc));
                json.WriteString("action", entry.Action);
                if (entry.WorkspaceId is { } workspaceId)
                {
                    json.WriteString("workspaceId", workspaceId);
                    json.WriteString("workspace", workspaces.GetValueOrDefault(workspaceId));
                }

                json.WriteString("by", entry.ActorUserId is null ? "nabu" : entry.WorkspaceId is null ? "someone_else" : "workspace_admin");
                if (entry.ActorUserId is null && personal.TryGetValue(entry.OutboxMessageId, out var data))
                {
                    json.WriteString("address", data.ClientIp);
                    json.WriteString("browser", data.UserAgent);
                }

                json.WriteString("details", DetailsAbout(entry.DetailsJson));
                json.WriteEndObject();
            }

            if (page.Count < 500)
            {
                break;
            }

            before = page[^1].Id;
        }

        json.WriteEndArray();
    }

    /// <summary>
    /// ADM-04 (ADR 0084): the failed sign-ins that matched no account but carry the person's address, as a sign-in
    /// provider gave it when it was turned away (the entry's target name). They are theirs too: in their data, and
    /// cleared when they are erased.
    /// </summary>
    private async Task<List<Guid>> SignInsRefusedUnderTheirAddressAsync(Guid userId, CancellationToken cancellationToken)
    {
        var address = await db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => new { u.Email, u.NormalizedEmail }).SingleOrDefaultAsync(cancellationToken);
        if (!auditOptions.Value.Enabled || address?.Email is null)
        {
            return [];
        }

        // The database compares without case; the address as stored covers one that does not.
        var named = await db.AuditPersonalData.AsNoTracking()
            .Where(p => p.TargetName == address.Email || p.TargetName == address.NormalizedEmail)
            .Select(p => p.OutboxMessageId)
            .ToListAsync(cancellationToken);
        return named.Count == 0
            ? []
            : await audit.AuditEntries.AsNoTracking()
                .Where(e => named.Contains(e.OutboxMessageId) && e.Action == "user.sign_in_failed" && e.TargetId == null)
                .Select(e => e.OutboxMessageId)
                .ToListAsync(cancellationToken);
    }

    /// <summary>An entry's details without other people's IDs (any <c>...UserId</c>, such as who received their content).</summary>
    private static string? DetailsAbout(string? detailsJson)
    {
        if (string.IsNullOrEmpty(detailsJson))
        {
            return detailsJson;
        }

        try
        {
            var details = JsonSerializer.Deserialize<Dictionary<string, string>>(detailsJson) ?? [];
            return JsonSerializer.Serialize(details.Where(d => !d.Key.EndsWith("UserId", StringComparison.OrdinalIgnoreCase)).ToDictionary());
        }
        catch (JsonException)
        {
            // Every event writes names and strings; anything else is left out rather than risk another person's data.
            return null;
        }
    }

    /// <summary>
    /// What stands in the way of erasing the person: being an API key, owning guides, pages or folders, and (when they erase
    /// themselves) being the only Owner of a workspace with other members. For a workspace's Owner erasing someone,
    /// the person must be deactivated there and belong to no other workspace. <paramref name="handingOver"/>: the
    /// Owner deactivates them first, in the same request, which hands their guides, pages and personal space to someone
    /// else; so neither those nor the deactivation stand in the way (ADM-09).
    /// </summary>
    public async Task<ErasureCheck> CheckAsync(Guid userId, Guid? byWorkspaceOwnerOf, CancellationToken cancellationToken, bool handingOver = false)
    {
        var blockers = new List<string>();
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.IsServiceAccount, u.ErasedUtc }).SingleOrDefaultAsync(cancellationToken);
        if (user is null || user.ErasedUtc is not null)
        {
            return new ErasureCheck([l["This person's data was already erased."]]);
        }

        if (user.IsServiceAccount)
        {
            blockers.Add(l["This is an API key: delete it on the API keys page."]);
        }

        var guides = handingOver ? 0 : await db.Guides.IgnoreQueryFilters().CountAsync(g => g.OwnerId == userId, cancellationToken);
        if (guides > 0)
        {
            blockers.Add(guides == 1
                ? l["They own 1 guide (in the trash too). Give it to someone else, or deactivate them and choose who receives their guides."]
                : l["They own {0} guides (in the trash too). Give them to someone else, or deactivate them and choose who receives their guides.", guides]);
        }

        var pages = handingOver ? 0 : await db.Pages.IgnoreQueryFilters().CountAsync(p => p.OwnerId == userId, cancellationToken);
        if (pages > 0)
        {
            blockers.Add(pages == 1
                ? l["They own 1 page (in the trash too). Deactivate them and choose who receives their guides and pages."]
                : l["They own {0} pages (in the trash too). Deactivate them and choose who receives their guides and pages.", pages]);
        }

        if (!handingOver && await db.Folders.IgnoreQueryFilters().AnyAsync(f => f.OwnerUserId == userId && (db.Folders.IgnoreQueryFilters().Any(c => c.ParentId == f.Id) || db.Guides.IgnoreQueryFilters().Any(g => g.FolderId == f.Id) || db.Pages.IgnoreQueryFilters().Any(p => p.FolderId == f.Id)), cancellationToken))
        {
            blockers.Add(l["Their personal space still holds folders, guides or pages. Deactivate them and choose who receives it."]);
        }

        var memberships = await db.WorkspaceMembers.IgnoreQueryFilters().AsNoTracking().Where(m => m.UserId == userId).ToListAsync(cancellationToken);
        if (byWorkspaceOwnerOf is { } workspaceId)
        {
            if (!memberships.Any(m => m.WorkspaceId == workspaceId && (m.DeactivatedUtc != null || handingOver)))
            {
                blockers.Add(l["Only members who are deactivated in this workspace can be erased here."]);
            }

            if (memberships.Any(m => m.WorkspaceId != workspaceId))
            {
                blockers.Add(l["They are a member of another workspace too. The server's operator can erase them."]);
            }
        }
        else
        {
            foreach (var owned in memberships.Where(m => m.Role == WorkspaceRole.Owner && m.DeactivatedUtc == null))
            {
                var others = await db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == owned.WorkspaceId && m.UserId != userId, cancellationToken);
                var otherOwners = await db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == owned.WorkspaceId && m.UserId != userId && m.Role == WorkspaceRole.Owner, cancellationToken);
                if (others > 0 && otherOwners == 0)
                {
                    var name = await db.Workspaces.Where(w => w.Id == owned.WorkspaceId).Select(w => w.Name).SingleAsync(cancellationToken);
                    blockers.Add(l["They are the only owner of {0}, which has other members. Make someone else an owner first.", name]);
                }
            }
        }

        return new ErasureCheck(blockers);
    }

    /// <summary>
    /// Erases the person's data (see the class), if <see cref="CheckAsync"/> finds nothing in the way. <paramref name="by"/>
    /// is one of the <see cref="UserErased"/> constants; <paramref name="actorUserId"/> is who did it (null for the
    /// operator).
    /// </summary>
    public async Task<OperationResult> EraseAsync(Guid userId, Guid? actorUserId, string by, Guid? byWorkspaceOwnerOf, CancellationToken cancellationToken)
    {
        var check = await CheckAsync(userId, byWorkspaceOwnerOf, cancellationToken);
        if (!check.CanErase)
        {
            return OperationResult.Fail(string.Join(" ", check.Blockers));
        }

        // The audit entries the person acted in or is the subject of, whose personal data (kept apart) is cleared.
        List<Guid> messages = auditOptions.Value.Enabled
            ? await audit.AuditEntries.AsNoTracking()
                .Where(e => e.ActorUserId == userId || (e.TargetType == "User" && e.TargetId == userId))
                .Select(e => e.OutboxMessageId)
                .ToListAsync(cancellationToken)
            : [];
        messages.AddRange(await SignInsRefusedUnderTheirAddressAsync(userId, cancellationToken));
        var now = Now;
        var subject = userId.ToString();
        var name = ErasedName(userId);
        var idText = userId.ToString("D");

        await db.InTransactionAsync(
            async ct =>
            {
                var email = await db.Users.Where(u => u.Id == userId).Select(u => u.NormalizedEmail).SingleAsync(ct);

                // ADM-09: their comments stay as they are, under the account's new name ("Deleted user #id"), so threads
                // read as they did. Mentions of them become plain text, in their own comments too.
                var mentioning = await db.Comments.Where(c => c.Body.Contains("(user:" + idText + ")")).ToListAsync(ct);
                foreach (var comment in mentioning)
                {
                    comment.Body = MarkdownLite.Unmention(comment.Body, userId, ErasedMention);
                }

                await db.CommentMentions.Where(m => m.UserId == userId).ExecuteDeleteAsync(ct);

                await db.Notifications.Where(n => n.UserId == userId).ExecuteDeleteAsync(ct);
                await db.Notifications.Where(n => n.ActorUserId == userId).ExecuteUpdateAsync(set => set.SetProperty(n => n.ActorUserId, (Guid?)null), ct);
                await db.NotificationPreferences.Where(p => p.UserId == userId).ExecuteDeleteAsync(ct);
                await db.GuideViews.Where(v => v.UserId == userId).ExecuteDeleteAsync(ct);
                await db.PageViews.Where(v => v.UserId == userId).ExecuteDeleteAsync(ct);

                // AI-07 (ADR 0062): the usage log and suggestions stay for the workspace, without the person.
                await db.AiUsage.Where(u => u.UserId == userId).ExecuteUpdateAsync(set => set.SetProperty(u => u.UserId, (Guid?)null), ct);
                await db.AiSuggestions.Where(x => x.CreatedByUserId == userId).ExecuteUpdateAsync(set => set.SetProperty(x => x.CreatedByUserId, (Guid?)null), ct);
                await db.AiSuggestions.Where(x => x.DecidedByUserId == userId).ExecuteUpdateAsync(set => set.SetProperty(x => x.DecidedByUserId, (Guid?)null), ct);
                await db.WorkspaceAiSettings.Where(x => x.UpdatedByUserId == userId).ExecuteUpdateAsync(set => set.SetProperty(x => x.UpdatedByUserId, (Guid?)null), ct);
                await db.AiPromptOverrides.Where(x => x.UpdatedByUserId == userId).ExecuteUpdateAsync(set => set.SetProperty(x => x.UpdatedByUserId, (Guid?)null), ct);

                // EXT-03 (ADR 0065): webhook messages that name them (who did it, or a comment of theirs), from the logs.
                var mention = userId.ToString("D");
                await db.WebhookDeliveries.Where(d => d.Payload.Contains(mention)).ExecuteDeleteAsync(ct);
                await db.Favourites.Where(f => f.UserId == userId).ExecuteDeleteAsync(ct);
                await db.Grants.Where(g => g.PrincipalType == PrincipalType.User && g.PrincipalId == userId).ExecuteDeleteAsync(ct);
                await db.TeamMembers.Where(t => t.UserId == userId).ExecuteDeleteAsync(ct);

                // Their empty personal spaces (CheckAsync made sure they are empty), then their memberships.
                var personal = db.Folders.IgnoreQueryFilters().Where(f => f.OwnerUserId == userId);
                await db.Grants.Where(g => g.ItemType == ItemType.Folder && personal.Any(f => f.Id == g.ItemId)).ExecuteDeleteAsync(ct);
                await personal.ExecuteDeleteAsync(ct);
                await db.WorkspaceMembers.IgnoreQueryFilters().Where(m => m.UserId == userId).ExecuteDeleteAsync(ct);
                if (email is not null)
                {
                    await db.Invitations.Where(i => i.NormalizedEmail == email).ExecuteDeleteAsync(ct);
                }

                // Recordings that never became guides, with their screenshots (the storage clean-up deletes the files).
                await db.Recordings.Where(r => r.UserId == userId && r.GuideId == null).ExecuteDeleteAsync(ct);

                // SEC-20: erased, the account can never sign in again, so it needs no block.
                await db.HoneyTrapIncidents.Where(i => i.UserId == userId).ExecuteDeleteAsync(ct);
                await db.AccessBlocks.Where(b => b.UserId == userId).ExecuteDeleteAsync(ct);

                await UserSessionService.EndAllAsync(db, userId, keep: null, ct);
                await db.ApiTokens.Where(t => t.UserId == userId).ExecuteDeleteAsync(ct);
                await db.UserLogins.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
                await db.UserTokens.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
                await db.UserClaims.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);

                // The audit log stays; what it keeps about them in the main database does not.
                foreach (var batch in messages.Chunk(1000))
                {
                    await db.AuditPersonalData.Where(p => batch.Contains(p.OutboxMessageId))
                        .ExecuteUpdateAsync(set => set.SetProperty(p => p.ClientIp, (string?)null).SetProperty(p => p.UserAgent, (string?)null).SetProperty(p => p.TargetName, (string?)null), ct);
                }

                await db.OutboxMessages.Where(m => m.DispatchedUtc != null && m.PayloadJson.Contains(idText)).ExecuteDeleteAsync(ct);

                var erasedUserName = "deleted-" + userId.ToString("N");
                var erasedEmail = erasedUserName + "@erased.invalid";
                await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(
                    set => set
                        .SetProperty(u => u.DisplayName, name)
                        .SetProperty(u => u.UserName, erasedUserName)
                        .SetProperty(u => u.NormalizedUserName, erasedUserName.ToUpperInvariant())
                        .SetProperty(u => u.Email, erasedEmail)
                        .SetProperty(u => u.NormalizedEmail, erasedEmail.ToUpperInvariant())
                        .SetProperty(u => u.EmailConfirmed, false)
                        .SetProperty(u => u.PasswordHash, (string?)null)
                        .SetProperty(u => u.PhoneNumber, (string?)null)
                        .SetProperty(u => u.PhoneNumberConfirmed, false)
                        .SetProperty(u => u.TwoFactorEnabled, false)
                        .SetProperty(u => u.LockoutEnabled, true)
                        .SetProperty(u => u.LockoutEnd, DateTimeOffset.MaxValue)
                        .SetProperty(u => u.AccessFailedCount, 0)
                        .SetProperty(u => u.SecurityStamp, Guid.NewGuid().ToString())
                        .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString())
                        .SetProperty(u => u.AvatarBlobKey, (string?)null)
                        .SetProperty(u => u.TimeZone, "UTC")
                        .SetProperty(u => u.DeactivatedUtc, u => u.DeactivatedUtc ?? now)
                        .SetProperty(u => u.ErasedUtc, now),
                    ct);
                events.Raise(new UserErased(userId, by) { ActorUserId = actorUserId });
                return true;
            },
            cancellationToken);

        // Extension sign-ins stop at their next use (ADR 0035).
        await authorizations.RevokeBySubjectAsync(subject, cancellationToken);
        await tokens.RevokeBySubjectAsync(subject, cancellationToken);
        await signIns.EndedAsync(userId, CancellationToken.None);
        LogErased(userId, by);
        return OperationResult.Ok;
    }

    private static async Task WriteArrayAsync<T>(Utf8JsonWriter json, string name, IEnumerable<T> items, Action<Utf8JsonWriter, T> write)
    {
        json.WriteStartArray(name);
        foreach (var item in items)
        {
            json.WriteStartObject();
            write(json, item);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        await json.FlushAsync();
    }

    private static void WriteDate(Utf8JsonWriter json, string name, DateTime? value)
    {
        if (value is { } date)
        {
            json.WriteString(name, DateTime.SpecifyKind(date, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The data of user {UserId} was erased ({By}).")]
    private partial void LogErased(Guid userId, string by);
}
