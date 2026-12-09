using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Pages;

namespace Nabu.IntegrationTests.Permissions;

/// <summary>
/// WP-3 permission matrix: for each scenario a fresh tree Top (unrestricted) &gt; Locked (Restricted) &gt; Inner, a guide
/// in each, owned by the workspace owner, and one grant (to the person or to their team) on one of them. Every
/// surface must agree with <see cref="PermissionRules"/>, which the unit tests pin down by example. ADR 0074: beside
/// each guide is a page, with an image block, given the same grant, and every surface of pages must agree too; so must
/// the folder tree, search, and comments on both.
/// </summary>
public sealed class PermissionMatrixFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Olive = "owner@example.com";

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public Dictionary<WorkspaceRole, TestBrowser> People { get; } = [];

    public Dictionary<WorkspaceRole, Guid> PersonIds { get; } = [];

    public TestBrowser Outsider { get; private set; } = null!;

    public Guid WorkspaceId { get; private set; }

    public List<Case> Cases { get; } = [];

    /// <summary>ADR 0074: each scenario's three folders, with what the rule gives the person on each.</summary>
    public List<FolderCase> FolderCases { get; } = [];

    /// <summary>A word in a page's title that no other page's title contains, to search for it alone.</summary>
    public static string SearchWordFor(int number, Place place) => $"mx{number:000}{place}";

    public async ValueTask InitializeAsync()
    {
        // Every case requests an export: lift the per-person limits for this fixture only (100 is the most allowed
        // waiting, so the test of page exports first runs those of guides).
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

        var workspaceId = WorkspaceId = await Factory.WorkspaceIdAsync("Acme");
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

                // The folders from the top down to (and with) the one in each place.
                List<FolderNode> ChainTo(Place place) => place switch
                {
                    Place.Top => [new(top.Id, false)],
                    Place.Locked => [new(top.Id, false), new(locked.Id, true)],
                    _ => [new(top.Id, false), new(locked.Id, true), new(inner.Id, false)],
                };

                var folderGrants = folderTarget is { } onFolder ? new Dictionary<Guid, AccessLevel> { [onFolder] = level } : [];
                foreach (var (place, folder) in new[] { (Place.Top, top), (Place.Locked, locked), (Place.Inner, inner) })
                {
                    var folderExpected = PermissionRules.Resolve(new PermissionFacts(subject, false, ChainTo(place), folderGrants, folder.Id));
                    FolderCases.Add(new FolderCase(subject, $"{subject}, {principal} {level} on {target}, folder {place}", folder.Id, n, place, folderExpected));
                }

                foreach (var (place, folder) in new[] { (Place.Top, top), (Place.Locked, locked), (Place.Inner, inner) })
                {
                    var guide = await Factory.CreateGuideAsync(Olive, $"Matrix {n} {place}", folder.Id);
                    var chain = ChainTo(place);

                    // ADR 0074: a page beside the guide, with an image block showing the guide's screenshot.
                    var pageTitle = $"Matrix page {n} {place} {SearchWordFor(n, place)}";
                    var pageId = await Factory.CreatePageAsync(workspaceId, oliveId, pageTitle, folder.Id, WorkspaceRole.Owner);
                    var image = new PageBlock
                    {
                        PageId = pageId,
                        SortOrder = 1000,
                        Kind = PageBlockKind.Image,
                        FileKey = guide.ImageKey,
                        FileName = "screen.webp",
                        ContentType = "image/webp",
                        Width = GuideData.ImageWidth,
                        Height = GuideData.ImageHeight,
                        Text = "The screen",
                        CreatedUtc = DateTime.UtcNow,
                        UpdatedUtc = DateTime.UtcNow,
                    };
                    await GuideData.ExecuteAsync(Factory, db =>
                    {
                        db.PageBlocks.Add(image);
                        return Task.CompletedTask;
                    });

                    var grants = new Dictionary<Guid, AccessLevel>();
                    var pageGrants = new Dictionary<Guid, AccessLevel>();
                    if (target == GrantTarget.Guide)
                    {
                        // An item grant: on the guide, and the same on the page.
                        await GuideData.ExecuteAsync(Factory, db =>
                        {
                            db.Grants.Add(NewGrant(ItemType.Guide, guide.Id));
                            db.Grants.Add(NewGrant(ItemType.Page, pageId));
                            return Task.CompletedTask;
                        });
                        grants[guide.Id] = level;
                        pageGrants[pageId] = level;
                    }
                    else if (folderTarget is { } granted && chain.Any(f => f.Id == granted))
                    {
                        // The folder grant reaches this guide (and page) only if the folder is on the way down to it.
                        grants[granted] = level;
                        pageGrants[granted] = level;
                    }

                    var expected = PermissionRules.Resolve(new PermissionFacts(subject, false, chain, grants, guide.Id));
                    var pageExpected = PermissionRules.Resolve(new PermissionFacts(subject, false, chain, pageGrants, pageId));
                    Cases.Add(new Case(subject, $"{subject}, {principal} {level} on {target}, guide in {place}", guide.Id, guide.ImageStepId, expected)
                    {
                        Number = n,
                        Place = place,
                        Target = target,
                        FolderId = folder.Id,
                        PageId = pageId,
                        PageTitle = pageTitle,
                        ImageBlockId = image.Id,
                        PageExpected = pageExpected,
                    });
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

    public sealed record Case(WorkspaceRole Subject, string Name, Guid GuideId, Guid ImageStepId, AccessLevel Expected)
    {
        /// <summary>The scenario's number, in its folders' names and its guide's and page's titles.</summary>
        public int Number { get; init; }

        public Place Place { get; init; }

        public GrantTarget Target { get; init; }

        /// <summary>The folder the guide and the page are in.</summary>
        public Guid FolderId { get; init; }

        /// <summary>ADR 0074: the page beside the guide, given the same grant.</summary>
        public Guid PageId { get; init; }

        public string PageTitle { get; init; } = string.Empty;

        public string SearchWord => PermissionMatrixFixture.SearchWordFor(Number, Place);

        /// <summary>The page's image block, which shows the guide's screenshot.</summary>
        public Guid ImageBlockId { get; init; }

        /// <summary>What the rule gives the person on the page.</summary>
        public AccessLevel PageExpected { get; init; }
    }

    /// <summary>ADR 0074: one of a scenario's folders and what the rule gives the person on it.</summary>
    public sealed record FolderCase(WorkspaceRole Subject, string Name, Guid FolderId, int Number, Place Place, AccessLevel Expected);
}

public sealed class PermissionMatrixTests(PermissionMatrixFixture app) : IClassFixture<PermissionMatrixFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>USR-07 (ADR 0025): the subjects who have a library; Guests have "Shared with you" instead.</summary>
    public static TheoryData<WorkspaceRole> LibraryReaders => [WorkspaceRole.Viewer, WorkspaceRole.Editor];

    [Fact]
    public void The_matrix_covers_every_level()
    {
        app.Cases.Select(c => c.Expected).Distinct().Should().BeEquivalentTo(Enum.GetValues<AccessLevel>());
        app.Cases.Should().HaveCountGreaterThan(150);

        // ADR 0074: the page beside each guide is given the same, so the rule gives the same on it.
        app.Cases.Should().AllSatisfy(c => c.PageExpected.Should().Be(c.Expected, c.Name));
        app.FolderCases.Select(c => c.Expected).Distinct().Should().BeEquivalentTo(Enum.GetValues<AccessLevel>());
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

            // The new title keeps the word the search test looks for.
            var edit = await browser.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{c.GuideId}", new { rowVersion = Convert.ToBase64String(rowVersion), title = $"Matrix edited {c.GuideId:N}" });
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
        var listed = await GuideIdsAsync(app.People[subject], string.Empty);

        var mine = app.Cases.Where(c => c.Subject == subject).ToList();
        listed.Intersect(mine.Select(c => c.GuideId)).Should().BeEquivalentTo(mine.Where(c => c.Expected >= AccessLevel.View).Select(c => c.GuideId));

        // Grants in the other subjects' scenarios are not this person's: only the role default reaches them, which is
        // every guide outside a Restricted folder.
        var others = app.Cases.Where(c => c.Subject != subject).ToList();
        listed.Intersect(others.Select(c => c.GuideId)).Should().BeEquivalentTo(others.Where(c => c.Name.EndsWith("guide in Top", StringComparison.Ordinal)).Select(c => c.GuideId));
    }

    [Fact]
    public async Task A_guest_has_no_library_search_or_member_list_and_sees_exactly_what_is_shared_with_them_USR_07()
    {
        var gus = app.People[WorkspaceRole.Guest];

        // v0.5 acceptance criterion 3: 404, in the browser and in the API, whatever the query.
        foreach (var url in new[]
        {
            "/w/acme", "/w/acme?q=Matrix", "/w/acme?view=favourites", "/w/acme/trash", "/w/acme/members",
            "/api/v1/guides", "/api/v1/guides?q=Matrix", "/api/v1/guides?site=example.com", "/api/v1/pages", "/api/v1/pages?q=Matrix",
            "/api/v1/folders", "/api/v1/workspace/members", "/api/v1/share-candidates?q=",
        })
        {
            (await gus.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
        }

        foreach (var c in app.FolderCases.Where(f => f.Subject == WorkspaceRole.Guest))
        {
            (await gus.GetAsync($"/w/acme?folder={c.FolderId}")).StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
        }

        // "Shared with you" lists exactly the guides and pages the rule lets them see: their own scenarios' grants,
        // and nothing of anyone else's (Guests have no role default).
        var (guides, pages) = await SharedWithAsync(gus);
        var mine = app.Cases.Where(c => c.Subject == WorkspaceRole.Guest).ToList();
        mine.Should().Contain(c => c.Expected == AccessLevel.None).And.Contain(c => c.Expected >= AccessLevel.View);
        guides.Should().BeEquivalentTo(mine.Where(c => c.Expected >= AccessLevel.View).Select(c => c.GuideId));
        pages.Should().BeEquivalentTo(mine.Where(c => c.PageExpected >= AccessLevel.View).Select(c => c.PageId));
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

    [Fact]
    public async Task The_page_api_viewer_and_image_agree_with_the_rule_as_a_guides_do_ADR_0074()
    {
        foreach (var c in app.Cases)
        {
            var browser = app.People[c.Subject];
            var api = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{c.PageId}");
            var viewer = await browser.GetAsync($"/pages/{c.PageId}");
            var image = await browser.GetAsync($"/pages/{c.PageId}/blocks/{c.ImageBlockId}/image");
            var rendition = await browser.GetAsync($"/pages/{c.PageId}/blocks/{c.ImageBlockId}/image?w=400");
            if (c.PageExpected == AccessLevel.None)
            {
                api.StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
                viewer.StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
                image.StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
                rendition.StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
                continue;
            }

            api.StatusCode.Should().Be(HttpStatusCode.OK, c.Name);
            (await api.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("permission").GetString().Should().Be(c.PageExpected.ToString(), c.Name);
            viewer.StatusCode.Should().Be(HttpStatusCode.OK, c.Name);
            image.StatusCode.Should().Be(HttpStatusCode.OK, c.Name);
            image.Content.Headers.ContentType!.MediaType.Should().Be("image/webp", c.Name);
            rendition.StatusCode.Should().Be(HttpStatusCode.OK, c.Name);
        }
    }

    [Fact]
    public async Task Editing_a_page_its_access_versions_and_exports_need_the_right_level_ADR_0074()
    {
        // A person may have at most 100 exports waiting: finish those of guides first, and these afterwards.
        await app.Factory.RunJobsAsync();
        foreach (var c in app.Cases)
        {
            var browser = app.People[c.Subject];
            var none = c.PageExpected == AccessLevel.None;
            HttpStatusCode Needs(AccessLevel level) => none ? HttpStatusCode.NotFound : c.PageExpected >= level ? HttpStatusCode.OK : HttpStatusCode.Forbidden;

            var rowVersion = await GuideData.QueryAsync(app.Factory, db => db.Pages.Where(p => p.Id == c.PageId).Select(p => p.RowVersion).SingleAsync(Token));
            var edit = await browser.SendJsonAsync(HttpMethod.Patch, $"/api/v1/pages/{c.PageId}", new { rowVersion = Convert.ToBase64String(rowVersion), title = c.PageTitle + " (checked)" });
            edit.StatusCode.Should().Be(Needs(AccessLevel.Edit), c.Name);
            (await browser.GetAsync($"/pages/{c.PageId}/edit")).StatusCode.Should().Be(Needs(AccessLevel.Edit), c.Name);
            (await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{c.PageId}/versions")).StatusCode.Should().Be(Needs(AccessLevel.Edit), c.Name);
            (await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{c.PageId}/access")).StatusCode.Should().Be(Needs(AccessLevel.Manage), c.Name);

            var export = await browser.RequestPageExportAsync(c.PageId, "Html");
            export.StatusCode.Should().Be(none ? HttpStatusCode.NotFound : HttpStatusCode.Accepted, c.Name);
        }

        await app.Factory.RunJobsAsync();
    }

    [Fact]
    public async Task Share_links_are_only_for_people_who_manage_the_guide_or_the_page_ADR_0074()
    {
        foreach (var c in app.Cases)
        {
            var browser = app.People[c.Subject];
            foreach (var (path, expected) in new[] { ($"/api/v1/guides/{c.GuideId}/link", c.Expected), ($"/api/v1/pages/{c.PageId}/link", c.PageExpected) })
            {
                (await browser.SendJsonAsync(HttpMethod.Get, path)).StatusCode.Should().Be(
                    expected == AccessLevel.None ? HttpStatusCode.NotFound : expected >= AccessLevel.Manage ? HttpStatusCode.OK : HttpStatusCode.Forbidden,
                    $"{c.Name}: {path}");
            }
        }
    }

    [Fact]
    public async Task Comments_are_read_with_view_and_added_with_comment_on_guides_and_pages_ADR_0074()
    {
        foreach (var c in app.Cases)
        {
            var browser = app.People[c.Subject];
            foreach (var (path, expected) in new[] { ($"/api/v1/guides/{c.GuideId}/comments", c.Expected), ($"/api/v1/pages/{c.PageId}/comments", c.PageExpected) })
            {
                var none = expected == AccessLevel.None;
                (await browser.SendJsonAsync(HttpMethod.Get, path)).StatusCode.Should().Be(none ? HttpStatusCode.NotFound : HttpStatusCode.OK, $"{c.Name}: {path}");
                (await browser.SendJsonAsync(HttpMethod.Post, path, new { body = "Checked against the matrix." })).StatusCode.Should().Be(
                    none ? HttpStatusCode.NotFound : expected >= AccessLevel.Comment ? HttpStatusCode.Created : HttpStatusCode.Forbidden,
                    $"{c.Name}: {path}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(LibraryReaders))]
    public async Task The_library_and_its_search_list_exactly_the_pages_a_member_can_see_ADR_0074(WorkspaceRole subject)
    {
        var browser = app.People[subject];
        var mine = app.Cases.Where(c => c.Subject == subject).ToList();
        var visible = mine.Where(c => c.PageExpected >= AccessLevel.View).Select(c => c.PageId).ToList();

        // Others' grants are not this person's: only the role default reaches their pages, outside Restricted folders.
        var others = app.Cases.Where(c => c.Subject != subject).ToList();
        var othersVisible = others.Where(c => c.Place == PermissionMatrixFixture.Place.Top).Select(c => c.PageId).ToList();
        foreach (var query in new[] { string.Empty, "q=Matrix" })
        {
            var listed = await PageIdsAsync(browser, query);
            listed.Intersect(mine.Select(c => c.PageId)).Should().BeEquivalentTo(visible, query);
            listed.Intersect(others.Select(c => c.PageId)).Should().BeEquivalentTo(othersVisible, query);
        }

        // The library page's search finds each page alone by a word of its title, only for a person who can see it.
        foreach (var c in mine)
        {
            var item = (await browser.OpenAsync($"/w/acme?q={c.SearchWord}")).QuerySelector($"[data-page-id='{c.PageId}']");
            if (c.PageExpected == AccessLevel.None)
            {
                item.Should().BeNull(c.Name);
                continue;
            }

            item.Should().NotBeNull(c.Name);
            item!.GetAttribute("data-page-permission").Should().Be(c.PageExpected.ToString(), c.Name);
        }
    }

    [Theory]
    [MemberData(nameof(LibraryReaders))]
    public async Task Search_finds_exactly_the_guides_a_member_can_see_ADR_0074(WorkspaceRole subject)
    {
        var browser = app.People[subject];
        var mine = app.Cases.Where(c => c.Subject == subject).ToList();
        var visible = mine.Where(c => c.Expected >= AccessLevel.View).Select(c => c.GuideId).ToHashSet();

        // The full-text index fills in the background: wait until it has every guide the person may find.
        var found = await GuideIdsAsync(browser, "q=Matrix");
        for (var waited = 0; !found.IsSupersetOf(visible) && waited < 60; waited++)
        {
            await Task.Delay(500, Token);
            found = await GuideIdsAsync(browser, "q=Matrix");
        }

        found.Intersect(mine.Select(c => c.GuideId)).Should().BeEquivalentTo(visible);
    }

    [Theory]
    [MemberData(nameof(LibraryReaders))]
    public async Task The_folder_tree_shows_exactly_the_folders_a_member_can_see_ADR_0074(WorkspaceRole subject)
    {
        var tree = await (await app.People[subject].SendJsonAsync(HttpMethod.Get, "/api/v1/folders")).Content.ReadFromJsonAsync<JsonElement>(Token);
        var listed = tree.EnumerateArray().ToDictionary(f => f.GetProperty("id").GetGuid(), f => f.GetProperty("permission").GetString());
        var mine = app.FolderCases.Where(f => f.Subject == subject).ToList();

        var visible = mine.Where(f => f.Expected >= AccessLevel.View).ToList();
        listed.Keys.Intersect(mine.Select(f => f.FolderId)).Should().BeEquivalentTo(visible.Select(f => f.FolderId));
        foreach (var folder in visible)
        {
            listed[folder.FolderId].Should().Be(folder.Expected.ToString(), folder.Name);
        }
    }

    [Fact]
    public async Task A_viewer_without_a_grant_sees_no_page_of_a_restricted_folder_anywhere_ADR_0074()
    {
        var vi = app.People[WorkspaceRole.Viewer];
        var olive = app.People[WorkspaceRole.Owner];
        var hidden = app.Cases.Where(c => c.Subject == WorkspaceRole.Viewer && c.Target == PermissionMatrixFixture.GrantTarget.None && c.Place != PermissionMatrixFixture.Place.Top).ToList();
        hidden.Should().HaveCount(2).And.OnlyContain(c => c.PageExpected == AccessLevel.None);

        var library = await PageIdsAsync(vi, string.Empty);
        var search = await PageIdsAsync(vi, "q=Matrix");
        foreach (var c in hidden)
        {
            // Not in the library, its folders or its search, in the API or on the page.
            library.Should().NotContain(c.PageId, c.Name);
            search.Should().NotContain(c.PageId, c.Name);
            (await PageIdsAsync(vi, $"q={c.SearchWord}")).Should().BeEmpty(c.Name);
            (await PageIdsAsync(vi, $"folder={c.FolderId}")).Should().BeEmpty(c.Name);
            (await vi.OpenAsync($"/w/acme?q={c.SearchWord}")).QuerySelectorAll("[data-page-id]").Should().BeEmpty(c.Name);
            (await vi.GetAsync($"/w/acme?folder={c.FolderId}")).StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);

            // Not through any address of the page, its files or what belongs to it.
            var exported = await olive.RequestPageExportAsync(c.PageId, "Html");
            exported.StatusCode.Should().Be(HttpStatusCode.Accepted, c.Name);
            var exportId = (await exported.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
            foreach (var url in new[]
            {
                $"/pages/{c.PageId}",
                $"/pages/{c.PageId}/edit",
                $"/pages/{c.PageId}/analytics",
                $"/pages/{c.PageId}/blocks/{c.ImageBlockId}/image",
                $"/pages/{c.PageId}/blocks/{c.ImageBlockId}/image?w=400",
                $"/api/v1/pages/{c.PageId}",
                $"/api/v1/pages/{c.PageId}/versions",
                $"/api/v1/pages/{c.PageId}/comments",
                $"/api/v1/pages/{c.PageId}/access",
                $"/api/v1/pages/{c.PageId}/link",
                $"/api/v1/pages/{c.PageId}/analytics",
                $"/api/v1/pages/{c.PageId}/exports/{exportId}",
                $"/api/v1/pages/{c.PageId}/exports/{exportId}/file",
            })
            {
                (await vi.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, $"{c.Name}: {url}");
            }

            (await vi.RequestPageExportAsync(c.PageId, "Html")).StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
            (await vi.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{c.PageId}/link", new { access = "Workspace" })).StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
            (await vi.SendJsonAsync(HttpMethod.Post, $"/api/v1/pages/{c.PageId}/comments", new { body = "Can I see this?" })).StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
        }

        // A page the Viewer can read, which shows the guides beside the hidden pages, shows nothing of them: neither in
        // Nabu nor through the page's share link.
        var top = app.FolderCases.Single(f => f.Subject == WorkspaceRole.Viewer && f.Number == hidden[0].Number && f.Place == PermissionMatrixFixture.Place.Top);
        var showcase = await app.Factory.CreatePageAsync(app.WorkspaceId, app.PersonIds[WorkspaceRole.Owner], "Matrix showcase", top.FolderId, WorkspaceRole.Owner);
        await GuideData.ExecuteAsync(app.Factory, db =>
        {
            db.PageBlocks.AddRange(hidden.Select((c, i) => new PageBlock
            {
                PageId = showcase,
                SortOrder = 500 + i,
                Kind = PageBlockKind.Guide,
                GuideId = c.GuideId,
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
            }));
            return Task.CompletedTask;
        });
        var link = await olive.SendJsonAsync(HttpMethod.Put, $"/api/v1/pages/{showcase}/link", new { access = "Workspace" });
        link.IsSuccessStatusCode.Should().BeTrue(await link.Content.ReadAsStringAsync(Token));
        var token = new Uri((await link.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("url").GetString()!).AbsolutePath.Split('/')[^1];

        var titles = hidden.Select(c => $"Matrix {c.Number} {c.Place}").ToList();
        (await olive.HtmlAsync($"/pages/{showcase}")).Should().ContainAll(titles, "the owner sees the guides, so the page would show them");
        foreach (var url in new[] { $"/pages/{showcase}", $"/s/{token}" })
        {
            var html = await vi.HtmlAsync(url);
            html.Should().Contain("page-guide-unavailable", url);
            foreach (var c in hidden)
            {
                html.Should().NotContain($"Matrix {c.Number} {c.Place}", url).And.NotContain(c.GuideId.ToString(), url).And.NotContain(c.ImageStepId.ToString(), url);
            }
        }
    }

    [Fact]
    public async Task Owners_and_admins_manage_every_page_and_outsiders_see_none_ADR_0074()
    {
        foreach (var c in app.Cases.Where((_, i) => i % 7 == 0))
        {
            foreach (var role in new[] { WorkspaceRole.Owner, WorkspaceRole.Admin })
            {
                var api = await app.People[role].SendJsonAsync(HttpMethod.Get, $"/api/v1/pages/{c.PageId}");
                (await api.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("permission").GetString().Should().Be("Manage", c.Name);
            }

            foreach (var url in new[]
            {
                $"/pages/{c.PageId}",
                $"/pages/{c.PageId}/blocks/{c.ImageBlockId}/image",
                $"/api/v1/pages/{c.PageId}",
                $"/api/v1/pages/{c.PageId}/comments",
                $"/api/v1/pages/{c.PageId}/link",
                $"/api/v1/guides/{c.GuideId}/comments",
                $"/api/v1/guides/{c.GuideId}/link",
            })
            {
                (await app.Outsider.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, $"{c.Name}: {url}");
            }

            (await app.Outsider.RequestPageExportAsync(c.PageId, "Html")).StatusCode.Should().Be(HttpStatusCode.NotFound, c.Name);
        }
    }

    /// <summary>Every guide the guide list (filtered by <paramref name="query"/>) shows the person, page by page.</summary>
    private static async Task<HashSet<Guid>> GuideIdsAsync(TestBrowser browser, string query)
    {
        var listed = new HashSet<Guid>();
        for (var page = 1; ; page++)
        {
            var body = await (await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides?pageSize=100&page={page}&{query}")).Content.ReadFromJsonAsync<JsonElement>(Token);
            var items = body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
            listed.UnionWith(items);
            if (items.Count < 100)
            {
                return listed;
            }
        }
    }

    /// <summary>USR-07: every guide and page a Guest's "Shared with you" page lists, a page of each at a time.</summary>
    private static async Task<(HashSet<Guid> Guides, HashSet<Guid> Pages)> SharedWithAsync(TestBrowser browser)
    {
        var guides = new HashSet<Guid>();
        var pages = new HashSet<Guid>();
        for (var page = 1; page < 50; page++)
        {
            var document = await browser.OpenAsync($"/w/acme/shared?p={page}&pp={page}");
            var guidesHere = document.QuerySelectorAll("#guide-list [data-guide-id]").Select(e => Guid.Parse(e.GetAttribute("data-guide-id")!)).ToList();
            var pagesHere = document.QuerySelectorAll("#shared-page-list [data-page-id]").Select(e => Guid.Parse(e.GetAttribute("data-page-id")!)).ToList();
            guides.UnionWith(guidesHere);
            pages.UnionWith(pagesHere);
            if (guidesHere.Count == 0 && pagesHere.Count == 0)
            {
                break;
            }
        }

        return (guides, pages);
    }

    /// <summary>ADR 0074: every page the page list (filtered by <paramref name="query"/>) shows the person, page by page.</summary>
    private static async Task<HashSet<Guid>> PageIdsAsync(TestBrowser browser, string query)
    {
        var listed = new HashSet<Guid>();
        for (var page = 1; ; page++)
        {
            var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/pages?pageSize=100&page={page}&{query}");
            response.StatusCode.Should().Be(HttpStatusCode.OK, query);
            var items = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
            listed.UnionWith(items);
            if (items.Count < 100)
            {
                return listed;
            }
        }
    }
}
