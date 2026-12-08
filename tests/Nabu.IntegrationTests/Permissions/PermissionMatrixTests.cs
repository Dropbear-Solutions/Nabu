using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Permissions;

/// <summary>
/// WP-3 permission matrix: for each scenario a fresh tree Top (unrestricted) &gt; Locked (Restricted) &gt; Inner, a guide
/// in each, owned by the workspace owner, and one grant (to the person or to their team) on one of them. Every
/// surface must agree with <see cref="PermissionRules"/>, which the unit tests pin down by example.
/// </summary>
public sealed class PermissionMatrixFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Olive = "owner@example.com";

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public Dictionary<WorkspaceRole, TestBrowser> People { get; } = [];

    public Dictionary<WorkspaceRole, Guid> PersonIds { get; } = [];

    public TestBrowser Outsider { get; private set; } = null!;

    public List<Case> Cases { get; } = [];

    public async ValueTask InitializeAsync()
    {
        // Every case requests an export: lift the per-person limits for this fixture only.
        Factory.Settings["Export:MaxPendingPerUser"] = "100";
        Factory.Settings["RateLimiting:ExportPermitLimit"] = "10000";
        var owner = new TestBrowser(Factory);
        await owner.SetupOwnerAsync(Factory, Olive, "Acme");
        People[WorkspaceRole.Owner] = owner;
        People[WorkspaceRole.Admin] = await owner.AddMemberAsync(Factory, "ada@example.com", WorkspaceRole.Admin);
        People[WorkspaceRole.Editor] = await owner.AddMemberAsync(Factory, "ed@example.com", WorkspaceRole.Editor);
        People[WorkspaceRole.Viewer] = await owner.AddMemberAsync(Factory, "vi@example.com", WorkspaceRole.Viewer);
        People[WorkspaceRole.Guest] = await owner.AddMemberAsync(Factory, "gus@example.com", WorkspaceRole.Viewer);
        await Factory.SetRoleAsync("Acme", "gus@example.com", WorkspaceRole.Guest);
        foreach (var (role, email) in new[] { (WorkspaceRole.Owner, Olive), (WorkspaceRole.Admin, "ada@example.com"), (WorkspaceRole.Editor, "ed@example.com"), (WorkspaceRole.Viewer, "vi@example.com"), (WorkspaceRole.Guest, "gus@example.com") })
        {
            PersonIds[role] = await Factory.UserIdAsync(email);
        }

        await Factory.CreateOwnerOfNewWorkspaceAsync("mallory@globex.example", "Globex");
        Outsider = new TestBrowser(Factory);
        await Outsider.SignInAsync("mallory@globex.example");

        var workspaceId = await Factory.WorkspaceIdAsync("Acme");
        var oliveId = PersonIds[WorkspaceRole.Owner];
        var subjects = new[] { WorkspaceRole.Guest, WorkspaceRole.Viewer, WorkspaceRole.Editor };

        // One team per subject, so a team grant reaches exactly that person.
        var teams = subjects.ToDictionary(r => r, r => new Team { WorkspaceId = workspaceId, Name = "Team of " + r, CreatedUtc = DateTime.UtcNow, CreatedByUserId = oliveId });
        await GuideData.ExecuteAsync(Factory, db =>
        {
            db.Teams.AddRange(teams.Values);
            db.TeamMembers.AddRange(teams.Select(t => new TeamMember { TeamId = t.Value.Id, UserId = PersonIds[t.Key], AddedUtc = DateTime.UtcNow }));
            return Task.CompletedTask;
        });

        var scenarios = new List<(GrantTarget Target, AccessLevel Level, PrincipalType Principal)> { (GrantTarget.None, AccessLevel.None, PrincipalType.User) };
        foreach (var target in new[] { GrantTarget.Guide, GrantTarget.Top, GrantTarget.Locked, GrantTarget.Inner })
        {
            foreach (var level in new[] { AccessLevel.View, AccessLevel.Comment, AccessLevel.Edit, AccessLevel.Manage })
            {
                scenarios.Add((target, level, PrincipalType.User));
            }

            scenarios.Add((target, AccessLevel.Edit, PrincipalType.Team));
        }

        var n = 0;
        foreach (var subject in subjects)
        {
            foreach (var (target, level, principal) in scenarios)
            {
                n++;
                var top = NewFolder(workspaceId, oliveId, $"Top {n}", null, restricted: false, boundary: null);
                var locked = NewFolder(workspaceId, oliveId, $"Locked {n}", top, restricted: true, boundary: null);
                var inner = NewFolder(workspaceId, oliveId, $"Inner {n}", locked, restricted: false, boundary: locked.Path);
                await GuideData.ExecuteAsync(Factory, db =>
                {
                    db.Folders.AddRange(top, locked, inner);
                    return Task.CompletedTask;
                });

                Grant NewGrant(ItemType type, Guid itemId) => new()
                {
                    WorkspaceId = workspaceId,
                    ItemType = type,
                    ItemId = itemId,
                    PrincipalType = principal,
                    PrincipalId = principal == PrincipalType.User ? PersonIds[subject] : teams[subject].Id,
                    Level = level,
                    CreatedByUserId = oliveId,
                    CreatedUtc = DateTime.UtcNow,
                };

                var folderTarget = target switch
                {
                    GrantTarget.Top => top.Id,
                    GrantTarget.Locked => locked.Id,
                    GrantTarget.Inner => inner.Id,
                    _ => (Guid?)null,
                };
                if (folderTarget is { } folderGrant)
                {
                    await GuideData.ExecuteAsync(Factory, db =>
                    {
                        db.Grants.Add(NewGrant(ItemType.Folder, folderGrant));
                        return Task.CompletedTask;
                    });
                }

                foreach (var (place, folder) in new[] { (Place.Top, top), (Place.Locked, locked), (Place.Inner, inner) })
                {
                    var guide = await Factory.CreateGuideAsync(Olive, $"Matrix {n} {place}", folder.Id);
                    var chain = new List<FolderNode> { new(top.Id, false) };
                    if (place != Place.Top)
                    {
                        chain.Add(new(locked.Id, true));
                    }

                    if (place == Place.Inner)
                    {
                        chain.Add(new(inner.Id, false));
                    }

                    var grants = new Dictionary<Guid, AccessLevel>();
                    if (target == GrantTarget.Guide)
                    {
                        await GuideData.ExecuteAsync(Factory, db =>
                        {
                            db.Grants.Add(NewGrant(ItemType.Guide, guide.Id));
                            return Task.CompletedTask;
                        });
                        grants[guide.Id] = level;
                    }
                    else if (folderTarget is { } granted && chain.Any(f => f.Id == granted))
                    {
                        // The folder grant reaches this guide only if the folder is on the way down to it.
                        grants[granted] = level;
                    }

                    var expected = PermissionRules.Resolve(new PermissionFacts(subject, false, chain, grants, guide.Id));
                    Cases.Add(new Case(subject, $"{subject}, {principal} {level} on {target}, guide in {place}", guide.Id, guide.ImageStepId, expected));
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in People.Values)
        {
            browser.Dispose();
        }

        Outsider.Dispose();
        await Factory.DisposeAsync();
    }

    private static Folder NewFolder(Guid workspaceId, Guid createdBy, string name, Folder? parent, bool restricted, string? boundary)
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
        folder.BoundaryPath = restricted ? folder.Path : boundary;
        return folder;
    }

    public enum Place
    {
        Top,
        Locked,
        Inner,
    }

    public enum GrantTarget
    {
        None,
        Guide,
        Top,
        Locked,
        Inner,
    }

    public sealed record Case(WorkspaceRole Subject, string Name, Guid GuideId, Guid ImageStepId, AccessLevel Expected);
}

public sealed class PermissionMatrixTests(PermissionMatrixFixture app) : IClassFixture<PermissionMatrixFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void The_matrix_covers_every_level()
    {
        app.Cases.Select(c => c.Expected).Distinct().Should().BeEquivalentTo(Enum.GetValues<AccessLevel>());
        app.Cases.Should().HaveCountGreaterThan(150);
    }

    [Fact]
    public async Task The_api_and_the_viewer_page_agree_with_the_rule()
    {
        foreach (var c in app.Cases)
        {
            var browser = app.People[c.Subject];
            var api = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{c.GuideId}");
            var page = await browser.GetAsync($"/guides/{c.GuideId}");
            if (c.Expected == AccessLevel.None)
            {
                api.StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
                page.StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
                continue;
            }

            api.StatusCode.Should().Be(HttpStatusCode.OK, c.Name);
            (await api.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("permission").GetString().Should().Be(c.Expected.ToString(), c.Name);
            page.StatusCode.Should().Be(HttpStatusCode.OK, c.Name);
        }
    }

    [Fact]
    public async Task Images_open_only_for_people_who_can_see_the_guide()
    {
        foreach (var c in app.Cases)
        {
            var image = await app.People[c.Subject].GetAsync($"/guides/{c.GuideId}/steps/{c.ImageStepId}/image");
            if (c.Expected == AccessLevel.None)
            {
                image.StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
                continue;
            }

            image.StatusCode.Should().Be(HttpStatusCode.Redirect, c.Name);
            (await app.People[c.Subject].GetAsync(TestBrowser.Location(image))).StatusCode.Should().Be(HttpStatusCode.OK, c.Name);
        }
    }

    [Fact]
    public async Task Editing_sharing_and_exporting_need_the_right_level()
    {
        foreach (var c in app.Cases)
        {
            var browser = app.People[c.Subject];
            var none = c.Expected == AccessLevel.None;
            var rowVersion = await GuideData.QueryAsync(app.Factory, db => db.Guides.Where(g => g.Id == c.GuideId).Select(g => g.RowVersion).SingleAsync(Token));
            var edit = await browser.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{c.GuideId}", new { rowVersion = Convert.ToBase64String(rowVersion), title = $"Edited {c.GuideId:N}" });
            edit.StatusCode.Should().Be(none ? HttpStatusCode.NotFound : c.Expected >= AccessLevel.Edit ? HttpStatusCode.OK : HttpStatusCode.Forbidden, c.Name);

            var shares = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{c.GuideId}/shares");
            shares.StatusCode.Should().Be(none ? HttpStatusCode.NotFound : c.Expected >= AccessLevel.Manage ? HttpStatusCode.OK : HttpStatusCode.Forbidden, c.Name);

            var export = await browser.RequestExportAsync(c.GuideId, "Markdown");
            export.StatusCode.Should().Be(none ? HttpStatusCode.NotFound : HttpStatusCode.Accepted, c.Name);
        }
    }

    [Theory]
    [InlineData(WorkspaceRole.Viewer)]
    [InlineData(WorkspaceRole.Editor)]
    public async Task The_library_lists_exactly_the_guides_a_member_can_see(WorkspaceRole subject)
    {
        var listed = new HashSet<Guid>();
        for (var page = 1; ; page++)
        {
            var body = await (await app.People[subject].SendJsonAsync(HttpMethod.Get, $"/api/v1/guides?pageSize=100&page={page}")).Content.ReadFromJsonAsync<JsonElement>(Token);
            var items = body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
            listed.UnionWith(items);
            if (items.Count < 100)
            {
                break;
            }
        }

        var mine = app.Cases.Where(c => c.Subject == subject).ToList();
        listed.Intersect(mine.Select(c => c.GuideId)).Should().BeEquivalentTo(mine.Where(c => c.Expected >= AccessLevel.View).Select(c => c.GuideId));

        // Grants in the other subjects' scenarios are not this person's: only the role default reaches them, which is
        // every guide outside a Restricted folder.
        var others = app.Cases.Where(c => c.Subject != subject).ToList();
        listed.Intersect(others.Select(c => c.GuideId)).Should().BeEquivalentTo(others.Where(c => c.Name.EndsWith("guide in Top", StringComparison.Ordinal)).Select(c => c.GuideId));
    }

    [Fact]
    public async Task Owners_and_admins_manage_everything_and_outsiders_see_nothing()
    {
        foreach (var c in app.Cases.Where((_, i) => i % 7 == 0))
        {
            foreach (var role in new[] { WorkspaceRole.Owner, WorkspaceRole.Admin })
            {
                var api = await app.People[role].SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{c.GuideId}");
                (await api.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("permission").GetString().Should().Be("Manage", c.Name);
            }

            (await app.Outsider.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{c.GuideId}")).StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
            (await app.Outsider.GetAsync($"/guides/{c.GuideId}/steps/{c.ImageStepId}/image")).StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
        }
    }
}
