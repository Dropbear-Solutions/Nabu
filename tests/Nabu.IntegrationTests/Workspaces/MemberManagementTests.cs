using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>USR-03: Owners and Admins manage members; Admins cannot touch Owners; a workspace always keeps an owner.</summary>
public sealed class MemberManagementTests(OwnerFixture app) : IClassFixture<OwnerFixture>
{
    [Theory]
    [InlineData(WorkspaceRole.Editor)]
    [InlineData(WorkspaceRole.Viewer)]
    public async Task Editors_and_viewers_cannot_open_the_workspace_pages(WorkspaceRole role)
    {
        using var member = await app.Owner.AddMemberAsync(app.Factory, $"{role}-pages@example.com".ToLowerInvariant(), role);

        foreach (var page in new[] { "/w/acme/members", "/w/acme/settings" })
        {
            TestBrowser.Location(await member.GetAsync(page)).Should().StartWith("/Account/AccessDenied", page);
        }

        (await member.OpenAsync("/")).QuerySelector("nav")!.TextContent.Should().NotContain("Members");
    }

    [Fact]
    public async Task Admins_cannot_create_owners_or_change_them()
    {
        using var admin = await app.Owner.AddMemberAsync(app.Factory, "admin-limits@example.com", WorkspaceRole.Admin);
        using var target = await app.Owner.AddMemberAsync(app.Factory, "admin-target@example.com", WorkspaceRole.Viewer);
        var ownerId = await UserIdAsync("owner@example.com");
        var targetId = await UserIdAsync("admin-target@example.com");

        var page = await admin.OpenAsync("/w/acme/members");
        page.QuerySelectorAll("select[name='Invite.Role'] option").Select(o => o.TextContent).Should().Equal("Admin", "Editor", "Viewer", "Guest");
        admin.FormNear("form[action*='handler=Remove']", "admin-target@example.com").Should().NotBeNull();
        page.QuerySelectorAll("form[action*='handler=Remove']").Should().NotContain(f => f.Closest("tr")!.TextContent.Contains("owner@example.com"));

        // Hand-crafted posts are refused by the service too.
        await admin.PostAsync("/w/acme/members?handler=ChangeRole", new Dictionary<string, string?> { ["userId"] = targetId.ToString(), ["role"] = "Owner" });
        await admin.PostAsync("/w/acme/members?handler=Remove", new Dictionary<string, string?> { ["userId"] = ownerId.ToString() });
        await admin.PostAsync("/w/acme/members?handler=Invite", new Dictionary<string, string?> { ["Invite.Email"] = "new-owner@example.com", ["Invite.Role"] = "Owner" });

        (await RoleAsync(targetId)).Should().Be(WorkspaceRole.Viewer);
        (await RoleAsync(ownerId)).Should().Be(WorkspaceRole.Owner);
        await using var scope = app.Factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Invitations.AnyAsync(i => i.Email == "new-owner@example.com", TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task Role_changes_and_removals_apply_immediately()
    {
        using var member = await app.Owner.AddMemberAsync(app.Factory, "promoted@example.com", WorkspaceRole.Viewer);
        TestBrowser.Location(await member.GetAsync("/w/acme/members")).Should().StartWith("/Account/AccessDenied");

        await app.Owner.OpenAsync("/w/acme/members");
        var change = await app.Owner.SubmitAsync(app.Owner.FormNear("form[action*='handler=ChangeRole']", "promoted@example.com"), new Dictionary<string, string?> { ["role"] = "Admin" });
        change.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await member.GetAsync("/w/acme/members")).StatusCode.Should().Be(HttpStatusCode.OK);

        await app.Owner.OpenAsync("/w/acme/members");
        await app.Owner.SubmitAsync(app.Owner.FormNear("form[action*='handler=Remove']", "promoted@example.com"));
        (await member.OpenAsync("/")).QuerySelector("h1")!.TextContent.Should().Be("You're not in a workspace yet");

        // USR-11: the workspace's pages no longer exist for them.
        (await member.GetAsync("/w/acme/members")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Nobody_can_change_their_own_membership()
    {
        var ownerId = await UserIdAsync("owner@example.com");
        await app.Owner.OpenAsync("/w/acme/members");

        await app.Owner.PostAsync("/w/acme/members?handler=ChangeRole", new Dictionary<string, string?> { ["userId"] = ownerId.ToString(), ["role"] = "Viewer" });
        await app.Owner.OpenAsync("/w/acme/members");

        app.Owner.Messages().Should().Contain("You can't change your own membership");
        (await RoleAsync(ownerId)).Should().Be(WorkspaceRole.Owner);
    }

    [Fact]
    public async Task Two_owners_demoting_each_other_at_once_leave_one_owner()
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        var factory = app.Factory;

        // A separate workspace with exactly two owners, so the fixture's owner is unaffected.
        var aId = await UserIdAsync("owner@example.com");
        using var b = await app.Owner.AddMemberAsync(factory, "co-owner@example.com", WorkspaceRole.Owner);
        var bId = await UserIdAsync("co-owner@example.com");
        var twoOwners = Guid.CreateVersion7();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Workspaces (Id, Name, DefaultLinkAccess, CreatedUtc) VALUES ({twoOwners}, 'Race', 0, SYSUTCDATETIME())",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO WorkspaceMembers (WorkspaceId, UserId, Role, JoinedUtc) VALUES ({twoOwners}, {aId}, 3, SYSUTCDATETIME()), ({twoOwners}, {bId}, 3, SYSUTCDATETIME())",
            TestContext.Current.CancellationToken);

        async Task<bool> DemoteAsync(Guid actor, Guid target)
        {
            await using var s = factory.Services.CreateAsyncScope();
            var result = await s.ServiceProvider.GetRequiredService<WorkspaceService>().ChangeRoleAsync(twoOwners, actor, target, WorkspaceRole.Admin, TestContext.Current.CancellationToken);
            return result.Succeeded;
        }

        var results = await Task.WhenAll(DemoteAsync(aId, bId), DemoteAsync(bId, aId));

        results.Count(r => r).Should().Be(1);
        (await db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == twoOwners && m.Role == WorkspaceRole.Owner, TestContext.Current.CancellationToken)).Should().Be(1);
    }

    private async Task<Guid> UserIdAsync(string email)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
    }

    private async Task<WorkspaceRole?> RoleAsync(Guid userId)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
        return await (from m in db.WorkspaceMembers
                      join w in db.Workspaces on m.WorkspaceId equals w.Id
                      where m.UserId == userId && w.Name == "Acme"
                      select (WorkspaceRole?)m.Role).SingleOrDefaultAsync(TestContext.Current.CancellationToken);
    }
}
