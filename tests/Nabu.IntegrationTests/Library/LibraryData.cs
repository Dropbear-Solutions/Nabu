using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Library;

/// <summary>Folders, grants and the trash for library tests (LIB-03, LIB-08).</summary>
public static class LibraryData
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A shared folder, straight into the database (the folder commands are tested on their own).</summary>
    public static async Task<Folder> CreateFolderAsync(this NabuAppFactory factory, Guid workspaceId, Guid createdBy, string name, Folder? parent = null, bool restricted = false)
    {
        var folder = new Folder
        {
            WorkspaceId = workspaceId,
            ParentId = parent?.Id,
            Name = name,
            Kind = FolderKind.Shared,
            IsRestricted = restricted,
            CreatedUtc = DateTime.UtcNow,
            CreatedByUserId = createdBy,
        };
        folder.Path = Folder.PathFor(parent?.Path, folder.Id);
        folder.BoundaryPath = restricted ? folder.Path : parent?.BoundaryPath;
        await GuideData.ExecuteAsync(factory, db =>
        {
            db.Folders.Add(folder);
            return Task.CompletedTask;
        });
        return folder;
    }

    public static Task GrantAsync(this NabuAppFactory factory, Guid workspaceId, ItemRef item, Guid userId, AccessLevel level, Guid createdBy) =>
        GuideData.ExecuteAsync(factory, db =>
        {
            db.Grants.Add(new Grant
            {
                WorkspaceId = workspaceId,
                ItemType = item.Type,
                ItemId = item.Id,
                PrincipalType = PrincipalType.User,
                PrincipalId = userId,
                Level = level,
                CreatedByUserId = createdBy,
                CreatedUtc = DateTime.UtcNow,
            });
            return Task.CompletedTask;
        });

    /// <summary>Runs <paramref name="action"/> with the trash service of a new scope, as one request would.</summary>
    public static async Task<T> WithTrashAsync<T>(this NabuAppFactory factory, Func<TrashService, Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(action);
        await using var scope = factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TrashService>());
    }

    /// <summary>Moves a guide to the trash as <paramref name="userId"/> would; returns the trash entry.</summary>
    public static async Task<Guid> TrashGuideAsync(this NabuAppFactory factory, Guid guideId, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var access = await scope.ServiceProvider.GetRequiredService<IPermissionService>().FindGuideAsync(guideId, userId, Ct);
        access.Should().NotBeNull("the person must be able to see the guide to delete it");
        var result = await scope.ServiceProvider.GetRequiredService<TrashService>().DeleteGuideAsync(access!, Ct);
        result.Succeeded.Should().BeTrue(result.Error);
        return result.Value!.Value;
    }

    /// <summary>Moves a folder to the trash as <paramref name="userId"/> would; returns the trash entry.</summary>
    public static async Task<Guid> TrashFolderAsync(this NabuAppFactory factory, Guid folderId, Guid userId)
    {
        var result = await factory.WithTrashAsync(t => t.DeleteFolderAsync(userId, folderId, Ct));
        result.Outcome.Should().Be(LibraryOutcome.Done, result.Error);
        return await GuideData.QueryAsync(factory, db => db.TrashEntries.Where(e => e.ItemId == folderId).Select(e => e.Id).SingleAsync(Ct));
    }

    /// <summary>Makes an entry look deleted at <paramref name="deletedUtc"/>, with everything deleted with it.</summary>
    public static Task BackdateAsync(this NabuAppFactory factory, Guid entryId, DateTime deletedUtc) =>
        GuideData.ExecuteAsync(factory, async db =>
        {
            await db.TrashEntries.Where(e => e.Id == entryId).ExecuteUpdateAsync(set => set.SetProperty(e => e.DeletedUtc, deletedUtc), Ct);
            await db.Guides.Where(g => g.TrashEntryId == entryId).ExecuteUpdateAsync(set => set.SetProperty(g => g.DeletedUtc, deletedUtc), Ct);
            await db.Folders.Where(f => f.TrashEntryId == entryId).ExecuteUpdateAsync(set => set.SetProperty(f => f.DeletedUtc, deletedUtc), Ct);
            await db.Pages.Where(p => p.TrashEntryId == entryId).ExecuteUpdateAsync(set => set.SetProperty(p => p.DeletedUtc, deletedUtc), Ct);
        });

    /// <summary>One run of the trash purge (LIB-08); returns how many entries left the trash.</summary>
    public static async Task<int> PurgeTrashAsync(this NabuAppFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TrashPurgeTask>().PurgeExpiredAsync(Ct);
    }

    public static Task<Folder> FolderAsync(this NabuAppFactory factory, Guid folderId) =>
        GuideData.QueryAsync(factory, db => db.Folders.AsNoTracking().SingleAsync(f => f.Id == folderId, Ct));

    public static Task<Core.Guides.Guide> GuideRowAsync(this NabuAppFactory factory, Guid guideId) =>
        GuideData.QueryAsync(factory, db => db.Guides.AsNoTracking().SingleAsync(g => g.Id == guideId, Ct));

    public static Task<List<string>> EventsAsync(this NabuAppFactory factory, string type) =>
        GuideData.QueryAsync(factory, db => db.OutboxMessages.AsNoTracking().Where(m => m.Type == type).Select(m => m.PayloadJson).ToListAsync(Ct));

    /// <summary>The personal space of a person in a workspace, if they have one yet.</summary>
    public static Task<Folder?> PersonalSpaceAsync(this NabuAppFactory factory, Guid workspaceId, Guid userId) =>
        GuideData.QueryAsync(factory, db => db.Folders.AsNoTracking().SingleOrDefaultAsync(f => f.WorkspaceId == workspaceId && f.Kind == FolderKind.Personal && f.OwnerUserId == userId, Ct));

    /// <summary>A new person with a confirmed account, made a member of <paramref name="workspaceId"/> with <paramref name="role"/>.</summary>
    public static async Task<Guid> AddMemberAsync(this NabuAppFactory factory, Guid workspaceId, string email, WorkspaceRole role)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var user = new NabuUser { UserName = email, Email = email, EmailConfirmed = true, DisplayName = email.Split('@')[0], CreatedUtc = DateTime.UtcNow };
        (await users.CreateAsync(user, Accounts.AccountScenarios.Password)).Succeeded.Should().BeTrue();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        db.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = workspaceId, UserId = user.Id, Role = role, JoinedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        return user.Id;
    }

    /// <summary>For tests that need the context itself.</summary>
    public static Task<T> QueryAsync<T>(this NabuAppFactory factory, Func<NabuDbContext, Task<T>> query) => GuideData.QueryAsync(factory, query);
}
