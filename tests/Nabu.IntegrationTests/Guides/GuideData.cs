using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;
using SkiaSharp;

namespace Nabu.IntegrationTests.Guides;

/// <summary>A guide seeded for a test: step 1 has a screenshot with a blurred region, step 2 is text only.</summary>
public sealed record SeededGuide(Guid Id, Guid ImageStepId, Guid TextStepId, string ImageKey);

/// <summary>Seeds guides, shares and links straight into the database and blob store (the API for them comes later).</summary>
public static class GuideData
{
    public const int ImageWidth = 400;
    public const int ImageHeight = 300;

    /// <summary>The blurred region of a seeded screenshot.</summary>
    public static readonly ImageRect Secret = new(40, 40, 160, 60);

    public static readonly StepView SeededView = new() { Highlight = new ImageRect(250, 200, 80, 30), Blurs = [Secret] };

    /// <summary>Creates a confirmed account that owns a new workspace of its own; returns its ID.</summary>
    public static async Task<Guid> CreateOwnerOfNewWorkspaceAsync(this NabuAppFactory factory, string email, string workspaceName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var user = new NabuUser { UserName = email, Email = email, EmailConfirmed = true, DisplayName = email.Split('@')[0], CreatedUtc = DateTime.UtcNow };
        (await users.CreateAsync(user, AccountScenarios.Password)).Succeeded.Should().BeTrue();
        scope.ServiceProvider.GetRequiredService<WorkspaceService>().StageWorkspace(workspaceName, user.Id);
        await scope.ServiceProvider.GetRequiredService<NabuDbContext>().SaveChangesAsync(TestContext.Current.CancellationToken);
        return user.Id;
    }

    public static Task<Guid> UserIdAsync(this NabuAppFactory factory, string email) =>
        QueryAsync(factory, db => db.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken));

    public static Task<Guid> WorkspaceIdAsync(this NabuAppFactory factory, string name) =>
        QueryAsync(factory, db => db.Workspaces.Where(w => w.Name == name).Select(w => w.Id).SingleAsync(TestContext.Current.CancellationToken));

    /// <summary>Creates a guide owned by <paramref name="ownerEmail"/> in their first workspace, with two steps.</summary>
    /// <param name="uniqueImage">
    /// Seeded screenshots are identical, so their guides share one stored image (ADR 0027); true gives this guide a
    /// picture of its own, for tests that watch a file being deleted.
    /// </param>
    public static async Task<SeededGuide> CreateGuideAsync(this NabuAppFactory factory, string ownerEmail, string title = "How to file an expense", Guid? folderId = null, bool uniqueImage = false)
    {
        var ownerId = await factory.UserIdAsync(ownerEmail);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var workspaceId = await db.WorkspaceMembers.Where(m => m.UserId == ownerId).OrderBy(m => m.JoinedUtc).Select(m => m.WorkspaceId).FirstAsync(TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        folderId ??= await scope.ServiceProvider.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspaceId, ownerId, TestContext.Current.CancellationToken);
        var guide = new Guide { WorkspaceId = workspaceId, OwnerId = ownerId, FolderId = folderId.Value, Title = title, CreatedUtc = now, UpdatedUtc = now, SourceDomain = "expenses.example.com" };

        var image = await scope.ServiceProvider.GetRequiredService<IImageProcessor>()
            .ProcessAsync(new MemoryStream(Screenshot(uniqueImage)), new ImageProcessingOptions { Lossless = true }, TestContext.Current.CancellationToken);
        var key = await scope.ServiceProvider.GetRequiredService<ContentStore>().StoreAsync(image.Data, "webp", TestContext.Current.CancellationToken);

        var imageStep = new Step
        {
            GuideId = guide.Id,
            SortOrder = 0,
            ActionType = StepActionType.Click,
            InstructionHtml = "<p>Click <strong>New expense</strong></p>",
            InstructionText = "Click New expense",
            PageUrl = "https://expenses.example.com/",
            PageTitle = "Expenses",
            ImageBlobKey = key,
            ImageWidth = image.Width,
            ImageHeight = image.Height,
            ViewJson = SeededView.ToJson(),
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        var textStep = new Step
        {
            GuideId = guide.Id,
            SortOrder = 1,
            ActionType = StepActionType.Manual,
            InstructionHtml = "<p>Wait for the receipt to upload.</p>",
            InstructionText = "Wait for the receipt to upload.",
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        guide.Steps.Add(imageStep);
        guide.Steps.Add(textStep);
        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return new SeededGuide(guide.Id, imageStep.Id, textStep.Id, key);
    }

    /// <summary>
    /// Creates a guide owned by <paramref name="ownerEmail"/> with text-only steps (LIB-02 tests search their words).
    /// <paramref name="updatedUtc"/> sets when it was last changed, for ordering tests.
    /// </summary>
    public static async Task<Guid> CreateTextGuideAsync(
        this NabuAppFactory factory,
        string ownerEmail,
        string title,
        string? description = null,
        IReadOnlyList<string>? steps = null,
        DateTime? updatedUtc = null)
    {
        var ownerId = await factory.UserIdAsync(ownerEmail);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var workspaceId = await db.WorkspaceMembers.Where(m => m.UserId == ownerId).OrderBy(m => m.JoinedUtc).Select(m => m.WorkspaceId).FirstAsync(TestContext.Current.CancellationToken);
        var when = updatedUtc ?? DateTime.UtcNow;
        var guide = new Guide
        {
            WorkspaceId = workspaceId,
            OwnerId = ownerId,
            FolderId = await scope.ServiceProvider.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspaceId, ownerId, TestContext.Current.CancellationToken),
            Title = title,
            DescriptionHtml = description is null ? string.Empty : $"<p>{System.Net.WebUtility.HtmlEncode(description)}</p>",
            DescriptionText = description ?? string.Empty,
            CreatedUtc = when,
            UpdatedUtc = when,
        };
        foreach (var (text, index) in (steps ?? []).Select((t, i) => (t, i)))
        {
            guide.Steps.Add(new Step
            {
                GuideId = guide.Id,
                SortOrder = index,
                ActionType = StepActionType.Manual,
                InstructionHtml = $"<p>{System.Net.WebUtility.HtmlEncode(text)}</p>",
                InstructionText = text,
                CreatedUtc = when,
                UpdatedUtc = when,
            });
        }

        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return guide.Id;
    }

    /// <summary>SHR-01: shares a guide with a person, as the share dialog does: a grant on the guide (ADR 0025).</summary>
    public static Task ShareAsync(this NabuAppFactory factory, Guid guideId, string email, SharePermission permission) =>
        ExecuteAsync(factory, async db =>
        {
            var userId = await db.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
            var guide = await db.Guides.Where(g => g.Id == guideId).Select(g => new { g.OwnerId, g.WorkspaceId }).SingleAsync(TestContext.Current.CancellationToken);
            db.Grants.Add(new Grant
            {
                WorkspaceId = guide.WorkspaceId,
                ItemType = ItemType.Guide,
                ItemId = guideId,
                PrincipalType = PrincipalType.User,
                PrincipalId = userId,
                Level = GuidePermissions.ToLevel(permission),
                CreatedByUserId = guide.OwnerId,
                CreatedUtc = DateTime.UtcNow,
            });
        });

    public static Task UnshareAsync(this NabuAppFactory factory, Guid guideId, string email) =>
        ExecuteAsync(factory, async db =>
        {
            var share = await (from s in db.Grants
                               join u in db.Users on s.PrincipalId equals u.Id
                               where s.ItemType == ItemType.Guide && s.ItemId == guideId && s.PrincipalType == PrincipalType.User && u.Email == email
                               select s).SingleAsync(TestContext.Current.CancellationToken);
            db.Grants.Remove(share);
        });

    /// <summary>
    /// Creates a share link row (SHR-02) and returns its ID. A guide has at most one active link, so an active link it
    /// already has is revoked first, as the share dialog would.
    /// </summary>
    public static async Task<Guid> CreateLinkAsync(this NabuAppFactory factory, Guid guideId, LinkAccess access, bool revoked = false)
    {
        var link = new ShareLink { GuideId = guideId, Access = access, TokenHash = RandomNumberGenerator.GetBytes(32), TokenProtected = "test", CreatedUtc = DateTime.UtcNow, RevokedUtc = revoked ? DateTime.UtcNow : null };
        await ExecuteAsync(factory, async db =>
        {
            if (!revoked)
            {
                await db.ShareLinks.Where(l => l.GuideId == guideId && l.RevokedUtc == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(l => l.RevokedUtc, DateTime.UtcNow), TestContext.Current.CancellationToken);
            }

            link.CreatedByUserId = await db.Guides.Where(g => g.Id == guideId).Select(g => g.OwnerId).SingleAsync(TestContext.Current.CancellationToken);
            db.ShareLinks.Add(link);
        });
        return link.Id;
    }

    public static Task RevokeLinkAsync(this NabuAppFactory factory, Guid linkId) =>
        ExecuteAsync(factory, async db => (await db.ShareLinks.SingleAsync(l => l.Id == linkId, TestContext.Current.CancellationToken)).RevokedUtc = DateTime.UtcNow);

    /// <summary>Changes a step's view as the editor will (M9): the stored JSON changes, renditions are not touched.</summary>
    public static Task SetViewAsync(this NabuAppFactory factory, Guid stepId, StepView view) =>
        ExecuteAsync(factory, async db => (await db.Steps.SingleAsync(s => s.Id == stepId, TestContext.Current.CancellationToken)).ViewJson = view.ToJson());

    /// <summary>
    /// GEN-06: puts a section heading into a guide as row <paramref name="position"/> (0 for the first), the way the
    /// generator stores one, and moves the later rows down. Returns its ID.
    /// </summary>
    public static Task<Guid> AddSectionAsync(this NabuAppFactory factory, Guid guideId, string title, int position) =>
        factory.AddRowAsync(guideId, StepKind.Section, null, title, position);

    /// <summary>EDT-07: inserts a callout of <paramref name="style"/> with one paragraph of text at <paramref name="position"/>.</summary>
    public static Task<Guid> AddCalloutAsync(this NabuAppFactory factory, Guid guideId, CalloutStyle style, string text, int position) =>
        factory.AddRowAsync(guideId, StepKind.Callout, style, text, position);

    private static async Task<Guid> AddRowAsync(this NabuAppFactory factory, Guid guideId, StepKind kind, CalloutStyle? style, string text, int position)
    {
        var now = DateTime.UtcNow;
        var section = new Step
        {
            GuideId = guideId,
            Kind = kind,
            CalloutStyle = style,
            ActionType = StepActionType.Manual,
            InstructionHtml = $"<p>{System.Net.WebUtility.HtmlEncode(text)}</p>",
            InstructionText = text,
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        await ExecuteAsync(factory, async db =>
        {
            var rows = await db.Steps.Where(s => s.GuideId == guideId).OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedUtc).ToListAsync(TestContext.Current.CancellationToken);
            rows.Insert(position, section);
            for (var i = 0; i < rows.Count; i++)
            {
                rows[i].SortOrder = i;
            }

            db.Steps.Add(section);
        });
        return section.Id;
    }

    /// <summary>GEN-05: turns a workspace's auto zoom on or off, as an admin can on the settings page.</summary>
    public static Task SetAutoZoomAsync(this NabuAppFactory factory, string workspaceName, bool on) =>
        ExecuteAsync(factory, db => db.Workspaces.Where(w => w.Name == workspaceName).ExecuteUpdateAsync(s => s.SetProperty(w => w.AutoZoom, on), TestContext.Current.CancellationToken));

    public static Task RemoveMemberAsync(this NabuAppFactory factory, string workspaceName, string email) =>
        ExecuteAsync(factory, async db =>
        {
            var member = await (from m in db.WorkspaceMembers
                                join w in db.Workspaces on m.WorkspaceId equals w.Id
                                join u in db.Users on m.UserId equals u.Id
                                where w.Name == workspaceName && u.Email == email
                                select m).SingleAsync(TestContext.Current.CancellationToken);
            db.WorkspaceMembers.Remove(member);
        });

    public static Task SetRoleAsync(this NabuAppFactory factory, string workspaceName, string email, WorkspaceRole role) =>
        ExecuteAsync(factory, async db =>
        {
            var member = await (from m in db.WorkspaceMembers
                                join w in db.Workspaces on m.WorkspaceId equals w.Id
                                join u in db.Users on m.UserId equals u.Id
                                where w.Name == workspaceName && u.Email == email
                                select m).SingleAsync(TestContext.Current.CancellationToken);
            member.Role = role;
        });

    /// <summary>
    /// ADR 0027 and 0028: runs the clean-up of stored images and renditions as if it were <paramref name="now"/>: the
    /// first run marks what nothing shows, a run a day later deletes it.
    /// </summary>
    public static async Task SweepImagesAsync(this NabuAppFactory factory, DateTime now)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var cleanup = scope.ServiceProvider.GetServices<Nabu.Core.Jobs.IMaintenanceTask>().OfType<StorageCleanupTask>().Single();
        await cleanup.SweepContentAsync(now, TestContext.Current.CancellationToken);
        await cleanup.SweepRenditionsAsync(now, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// ADR 0028: the renditions readers get of a step's image (they may be shared with copies of the step). The editor's
    /// image (<see cref="RenditionSizes.Editor"/>, PRV-07) and its smaller copies (GEN-07, ADR 0074) are left out: they
    /// exist once an editor has opened the guide.
    /// </summary>
    public static Task<List<ImageRendition>> RenditionsAsync(this NabuAppFactory factory, Guid stepId) =>
        QueryAsync(factory, db => (from s in db.Steps.IgnoreQueryFilters()
                                   join r in db.ImageRenditions on s.ImageSourceHash equals r.SourceHash
                                   where s.Id == stepId && r.Size >= RenditionSizes.Full
                                   select r).AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));

    /// <summary>A flattened image URL for a step, as the viewer would get it for <paramref name="audience"/>.</summary>
    public static async Task<string> FlattenedUrlAsync(this NabuAppFactory factory, Guid stepId, MediaAudience audience)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var step = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Steps.AsNoTracking().SingleAsync(s => s.Id == stepId, TestContext.Current.CancellationToken);
        var image = await scope.ServiceProvider.GetRequiredService<GuideMediaService>().FlattenedAsync(step, audience, TestContext.Current.CancellationToken);
        return image!.Url;
    }

    /// <summary>Signs any key for any audience and guide, as if the server had issued the URL; no audience signs it alone.</summary>
    public static string Sign(this NabuAppFactory factory, string key, MediaAudience? audience, Guid guideId)
    {
        var signer = factory.Services.GetRequiredService<MediaUrlSigner>();
        return audience is { } a ? signer.CreateUrl(key, a, MediaContext.ForGuide(guideId)) : signer.CreateUrl(key);
    }

    public static async Task<T> QueryAsync<T>(NabuAppFactory factory, Func<NabuDbContext, Task<T>> query)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(query);
        await using var scope = factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NabuDbContext>());
    }

    public static async Task ExecuteAsync(NabuAppFactory factory, Func<NabuDbContext, Task> change)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(change);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        await change(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A screenshot whose "secret" region is fine black-and-white text-like stripes on white, so a test can tell
    /// whether the region is intact (original) or destroyed (flattened). <paramref name="unique"/> adds a pixel of a
    /// random colour in a corner, so the picture is unlike any other.
    /// </summary>
    public static byte[] Screenshot(bool unique = false)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(ImageWidth, ImageHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.White);
        if (unique)
        {
            var colour = RandomNumberGenerator.GetBytes(3);
            bitmap.SetPixel(ImageWidth - 1, ImageHeight - 1, new SKColor(colour[0], colour[1], colour[2]));
        }

        for (var x = Secret.X; x < Secret.Right; x += 2)
        {
            for (var y = Secret.Y; y < Secret.Bottom; y++)
            {
                bitmap.SetPixel(x, y, SKColors.Black);
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Average difference between horizontal neighbours inside <see cref="Secret"/>: ~255 intact, small when destroyed.</summary>
    public static double SecretDetail(byte[] encoded)
    {
        using var bitmap = SKBitmap.Decode(encoded);
        bitmap.Should().NotBeNull();
        var total = 0d;
        var y = Secret.Y + (Secret.Height / 2);
        for (var x = Secret.X + 1; x < Secret.Right; x++)
        {
            total += Math.Abs(bitmap.GetPixel(x, y).Red - bitmap.GetPixel(x - 1, y).Red);
        }

        return total / (Secret.Width - 1);
    }
}
