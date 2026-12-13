using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Upgrade;

/// <summary>
/// One v0.1 install, upgraded: the v0.1 baseline's database is restored, its blob store unpacked, and the current
/// application started on them (which applies every newer migration) and left to run its background jobs.
/// </summary>
public sealed class UpgradedFromV01Fixture(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly Dictionary<string, TestBrowser> _browsers = [];

    public BaselineManifest Manifest { get; private set; } = null!;

    public NabuAppFactory Factory { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var folder = Baseline.Folder(V01BaselineGenerator.Version);
        Manifest = Baseline.ReadManifest(folder);
        Factory = new NabuAppFactory(await Baseline.RestoreAsync(sql, folder));
        Factory.Settings["Storage:Encryption:Enabled"] = "true";
        Factory.Settings["Storage:Encryption:Key"] = Manifest.StorageKey;
        Baseline.ExtractBlobs(folder, Factory.BlobRoot);

        // Starting the server applies the migrations (DEP-05); then the jobs an upgrade queues run to the end.
        _ = Factory.Server;
        await Factory.RunJobsAsync();
    }

    /// <summary>A browser signed in as <paramref name="email"/> with the baseline's password.</summary>
    public async Task<TestBrowser> BrowserAsync(string email)
    {
        if (!_browsers.TryGetValue(email, out var browser))
        {
            browser = new TestBrowser(Factory);
            var response = await browser.SignInAsync(email, Manifest.Password);
            response.StatusCode.Should().Be(HttpStatusCode.Redirect, $"{email} should still sign in with their password");
            TestBrowser.Location(response).Should().NotContain("Login", $"{email} should be signed in, not sent back to the sign-in page");
            _browsers[email] = browser;
        }

        return browser;
    }

    public async Task<T> QueryAsync<T>(Func<NabuDbContext, Task<T>> query)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NabuDbContext>());
    }

    public Task<string> Sha256Async(string key) => Baseline.Sha256Async(Factory.Services.GetRequiredService<IBlobStore>(), key);

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        await Factory.DisposeAsync();
    }
}

/// <summary>
/// DEP-13, ADR 0021: a v0.1 install upgrades to this version with no data loss and no change to who can see what.
/// Each milestone that changes how data is stored updates these checks to look for the same facts in the new shape.
/// </summary>
[Trait("Category", "Upgrade")]
public sealed class UpgradeFromV01Tests(UpgradedFromV01Fixture app) : IClassFixture<UpgradedFromV01Fixture>
{
    /// <summary>
    /// Tables whose rows are people's data and must all still be there. When a milestone replaces a table, it moves
    /// the table's facts to a check below and takes it off this list. (GuideShares is no longer used after M2 but is
    /// kept untouched for one release, ADR 0025; its facts are checked as grants below.)
    /// </summary>
    private static readonly string[] UnchangedTables =
    [
        "AspNetUsers", "AspNetUserLogins", "Workspaces", "WorkspaceMembers", "Invitations", "Guides", "GuideShares",
        "ShareLinks", "Recordings", "RecordingEvents", "ExportFiles",
    ];

    private BaselineManifest Manifest => app.Manifest;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_migration_is_applied_on_top_of_the_v0_1_ones()
    {
        var (applied, known) = await app.QueryAsync(async db => (
            (await db.Database.GetAppliedMigrationsAsync(Token)).ToList(),
            db.Database.GetMigrations().ToList()));

        applied.Should().Equal(known);
        applied.Take(Manifest.Migrations.Count).Should().Equal(Manifest.Migrations);
    }

    [Fact]
    public async Task No_rows_of_people_s_data_are_lost()
    {
        var rows = await Baseline.TableRowsAsync(app.Factory.ConnectionString);
        foreach (var table in UnchangedTables)
        {
            rows.GetValueOrDefault(table).Should().Be(Manifest.TableRows[table], $"the {table} table should keep every row");
        }
    }

    [Fact]
    public async Task People_keep_their_profiles_sign_ins_and_memberships()
    {
        foreach (var expected in Manifest.Users)
        {
            var user = await app.QueryAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == expected.Id, Token));
            user.Email.Should().Be(expected.Email);
            user.DisplayName.Should().Be(expected.DisplayName);
            user.TimeZone.Should().Be(expected.TimeZone);
            user.Culture.Should().Be(expected.Culture);
            user.ColourMode.Should().Be(Nabu.Core.Accounts.ColourMode.Light, "people who had an account keep the light look they know (ADR 0030)");

            var logins = await app.QueryAsync(db => db.UserLogins.Where(l => l.UserId == expected.Id).Select(l => l.LoginProvider + ":" + l.ProviderKey).ToListAsync(Token));
            logins.Should().BeEquivalentTo(expected.Logins);

            var memberships = await app.QueryAsync(db => db.WorkspaceMembers.Where(m => m.UserId == expected.Id).Select(m => new { m.WorkspaceId, m.Role }).ToListAsync(Token));
            memberships.Select(m => new BaselineMembership(m.WorkspaceId, m.Role.ToString())).Should().BeEquivalentTo(expected.Memberships);

            if (expected.AvatarKey is not null)
            {
                (await app.Sha256Async(user.AvatarBlobKey!)).Should().Be(Manifest.BlobSha256[expected.AvatarKey], "the profile picture should be unchanged");
            }

            if (expected.HasPassword)
            {
                await app.BrowserAsync(expected.Email);
            }
        }
    }

    [Fact]
    public async Task Workspaces_and_invitations_are_unchanged()
    {
        foreach (var expected in Manifest.Workspaces)
        {
            var workspace = await app.QueryAsync(db => db.Workspaces.AsNoTracking().SingleAsync(w => w.Id == expected.Id, Token));
            workspace.Name.Should().Be(expected.Name);
            workspace.DefaultLinkAccess.ToString().Should().Be(expected.DefaultLinkAccess);
            workspace.EntraTenantId.Should().Be(expected.EntraTenantId);
            if (expected.LogoKey is not null)
            {
                (await app.Sha256Async(workspace.LogoBlobKey!)).Should().Be(Manifest.BlobSha256[expected.LogoKey], "the logo should be unchanged");
            }
        }

        foreach (var expected in Manifest.Invitations)
        {
            var invitation = await app.QueryAsync(db => db.Invitations.AsNoTracking().SingleAsync(i => i.Id == expected.Id, Token));
            new BaselineInvitation(invitation.Id, invitation.WorkspaceId, invitation.Email, invitation.Role.ToString(), invitation.AcceptedUtc is not null, invitation.RevokedUtc is not null)
                .Should().Be(expected);
        }
    }

    [Fact]
    public async Task Workspaces_get_an_address_from_their_name_and_old_addresses_lead_there()
    {
        // USR-11 (ADR 0034): the upgraded server gives each workspace its slug when it starts.
        var slugs = await app.QueryAsync(db => db.Workspaces.AsNoTracking().ToDictionaryAsync(w => w.Name, w => w.Slug, Token));
        Manifest.Workspaces.Select(w => slugs[w.Name]).Should().Equal("acme", "globex");

        // Ed, in both workspaces, finds the first he joined at the old home page and the other in the navbar.
        using var ed = new TestBrowser(app.Factory);
        (await ed.SignInAsync("ed@example.com", Manifest.Password)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        TestBrowser.Location(await ed.GetAsync("/?view=favourites")).Should().Be("/w/acme?view=favourites");
        var library = await ed.OpenAsync("/trash");
        ed.PageUrl.Should().Be("/w/acme/trash");
        library.QuerySelectorAll("#workspace-switcher a.dropdown-item").Select(a => a.GetAttribute("href")).Should().Equal("/w/acme", "/w/globex");
    }

    [Fact]
    public async Task Workspaces_keep_making_guides_as_before_until_an_admin_turns_auto_zoom_on()
    {
        // GEN-05 (ADR 0033): no crop at generation in a workspace from before v0.5. GEN-06: every row of an existing
        // guide stays a step.
        var ids = Manifest.Workspaces.Select(w => w.Id).ToList();
        var autoZoom = await app.QueryAsync(db => db.Workspaces.AsNoTracking().Where(w => ids.Contains(w.Id)).Select(w => w.AutoZoom).ToListAsync(Token));
        autoZoom.Should().HaveCount(ids.Count).And.OnlyContain(on => !on);
        (await app.QueryAsync(db => db.Steps.IgnoreQueryFilters().AnyAsync(s => s.Kind != StepKind.Step, Token))).Should().BeFalse();
    }

    [Fact]
    public async Task Guides_keep_their_text_steps_layers_and_screenshots()
    {
        foreach (var expected in Manifest.Guides.Where(g => !g.Deleted))
        {
            var guide = await app.QueryAsync(db => db.Guides.AsNoTracking().SingleAsync(g => g.Id == expected.Id, Token));
            guide.WorkspaceId.Should().Be(expected.WorkspaceId);
            guide.OwnerId.Should().Be(expected.OwnerId);
            guide.Title.Should().Be(expected.Title);
            guide.DescriptionHtml.Should().Be(expected.DescriptionHtml);
            guide.Status.ToString().Should().Be(expected.Status);
            guide.SourceDomain.Should().Be(expected.SourceDomain);
            guide.Language.Should().Be(Manifest.Users.Single(u => u.Id == expected.OwnerId).Culture, "L10N-03: an existing guide is in its owner's language");

            var steps = await app.QueryAsync(db => db.Steps.AsNoTracking().Where(s => s.GuideId == expected.Id).OrderBy(s => s.SortOrder).ToListAsync(Token));
            var expectedSteps = expected.Steps.Where(s => !s.Deleted).OrderBy(s => s.SortOrder).ToList();
            steps.Select(s => s.Id).Should().Equal(expectedSteps.Select(s => s.Id), $"guide {expected.Title} should keep its steps in order");
            foreach (var (step, want) in steps.Zip(expectedSteps))
            {
                step.ActionType.ToString().Should().Be(want.ActionType);
                step.InstructionHtml.Should().Be(want.InstructionHtml);
                step.InstructionText.Should().Be(want.InstructionText);
                step.PageUrl.Should().Be(want.PageUrl);
                step.PageTitle.Should().Be(want.PageTitle);
                step.TypedValue.Should().Be(want.TypedValue);
                step.NeedsReview.Should().Be(want.NeedsReview);
                StepView.Parse(step.ViewJson).ToJson().Should().Be(StepView.Parse(want.ViewJson).ToJson(), "the highlight, crop and blur layers should be unchanged");
                if (want.ImageKey is null)
                {
                    step.ImageBlobKey.Should().BeNull();
                }
                else
                {
                    (step.ImageWidth, step.ImageHeight).Should().Be((want.ImageWidth, want.ImageHeight));
                    (await app.Sha256Async(step.ImageBlobKey!)).Should().Be(Manifest.BlobSha256[want.ImageKey], "the original screenshot should be unchanged");

                    // ADR 0027: the re-key job queued at start-up moved it to its content address.
                    step.ImageBlobKey.Should().Be($"sha256/{Manifest.BlobSha256[want.ImageKey]}.webp", "the screenshot should have moved to its content address");
                }
            }
        }
    }

    [Fact]
    public async Task Deleted_guides_stay_out_of_sight_in_the_trash_and_deleted_steps_stay_gone()
    {
        foreach (var expected in Manifest.Guides)
        {
            var owner = Manifest.Users.Single(u => u.Id == expected.OwnerId);
            var browser = await app.BrowserAsync(owner.Email);
            var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{expected.Id}");
            if (expected.Deleted)
            {
                response.StatusCode.Should().Be(HttpStatusCode.NotFound, $"the deleted guide {expected.Title} should stay hidden");

                // LIB-08 (ADR 0031): it is in the trash, on its own, so it can be restored until its retention ends.
                var entry = await app.QueryAsync(db => db.TrashEntries.AsNoTracking().SingleOrDefaultAsync(t => t.ItemType == Nabu.Core.Permissions.ItemType.Guide && t.ItemId == expected.Id, Token));
                entry.Should().NotBeNull($"the deleted guide {expected.Title} should be in the trash");
                (await app.QueryAsync(db => db.Guides.IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == expected.Id, Token))).TrashEntryId.Should().Be(entry!.Id);
                continue;
            }

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var steps = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("id").GetGuid());
            steps.Intersect(expected.Steps.Where(s => s.Deleted).Select(s => s.Id)).Should().BeEmpty("deleted steps should not come back");
        }
    }

    [Fact]
    public async Task Nobody_can_see_or_do_more_or_less_than_before()
    {
        foreach (var expected in Manifest.Access)
        {
            var browser = await app.BrowserAsync(expected.Email);
            var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{expected.GuideId}");
            var permission = response.StatusCode == HttpStatusCode.NotFound
                ? "None"
                : (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("permission").GetString();
            permission.Should().Be(expected.Permission, $"{expected.Email} on guide {expected.GuideId}");
        }
    }

    /// <summary>ADR 0025 (M2): v0.1's shares are grants of the same level, and each guide is in its owner's personal space.</summary>
    [Fact]
    public async Task Shares_became_grants_and_each_guide_is_in_its_owner_s_personal_space()
    {
        var grants = await app.QueryAsync(db => db.Grants.AsNoTracking()
            .Where(g => g.ItemType == Core.Permissions.ItemType.Guide && g.PrincipalType == Core.Permissions.PrincipalType.User)
            .Select(g => new { g.ItemId, g.PrincipalId, g.Level })
            .ToListAsync(Token));
        grants.Select(g => new BaselineShare(g.ItemId, g.PrincipalId, Core.Guides.GuidePermissions.ToShare(g.Level).ToString()))
            .Should().BeEquivalentTo(Manifest.Shares);

        foreach (var guide in Manifest.Guides)
        {
            var folder = await app.QueryAsync(db => (from g in db.Guides.AsNoTracking()
                                                     join f in db.Folders.AsNoTracking() on g.FolderId equals f.Id
                                                     where g.Id == guide.Id
                                                     select f).SingleAsync(Token));
            folder.Kind.Should().Be(Core.Permissions.FolderKind.Personal);
            folder.OwnerUserId.Should().Be(guide.OwnerId);
            folder.WorkspaceId.Should().Be(guide.WorkspaceId);
            folder.IsRestricted.Should().BeTrue("nobody may see a guide after the upgrade who could not before");
        }
    }

    [Fact]
    public async Task Share_links_open_as_before_and_can_still_be_copied()
    {
        using var anonymous = app.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = TestBrowser.BaseAddress, AllowAutoRedirect = false });
        foreach (var link in Manifest.Links)
        {
            var response = await anonymous.GetAsync(new Uri($"/s/{link.Token}", UriKind.Relative), Token);
            var expected = link switch
            {
                { Revoked: true } => HttpStatusCode.NotFound,
                { Access: "Anyone" } => HttpStatusCode.OK,
                _ => HttpStatusCode.Redirect,
            };
            response.StatusCode.Should().Be(expected, $"the {link.Access} link (revoked: {link.Revoked}) should behave as in v0.1");
            if (link.Revoked)
            {
                continue;
            }

            // The token is stored encrypted with the Data Protection key ring, which the storage key encrypts (ADR 0018).
            var guide = Manifest.Guides.Single(g => g.Id == link.GuideId);
            var owner = await app.BrowserAsync(Manifest.Users.Single(u => u.Id == guide.OwnerId).Email);
            var state = await (await owner.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{link.GuideId}/link")).Content.ReadFromJsonAsync<JsonElement>(Token);
            new Uri(state.GetProperty("link").GetProperty("url").GetString()!).AbsolutePath.Should().Be($"/s/{link.Token}");
        }
    }

    [Fact]
    public async Task Recordings_and_exports_are_kept()
    {
        foreach (var expected in Manifest.Recordings)
        {
            var recording = await app.QueryAsync(db => db.Recordings.AsNoTracking().SingleAsync(r => r.Id == expected.Id, Token));
            var events = await app.QueryAsync(db => db.RecordingEvents.AsNoTracking().Where(e => e.RecordingId == expected.Id).ToListAsync(Token));
            new BaselineRecording(recording.Id, recording.UserId, recording.Status.ToString(), recording.GuideId, events.Count).Should().Be(expected);

            // ADR 0045: recordings and events from v0.1 keep their sequence numbers; they have no client ids, and came from
            // the browser.
            (recording.Source, recording.ClientId).Should().Be((RecordingSource.Browser, (Guid?)null));
            events.Should().OnlyContain(e => e.ClientId == null && e.ImageUploadBytes == null && e.ImageReceivedBytes == null);
            events.Select(e => e.Sequence).Should().OnlyHaveUniqueItems().And.OnlyContain(s => s >= 1 && s <= events.Count);
        }

        foreach (var expected in Manifest.Exports)
        {
            var export = await app.QueryAsync(db => db.ExportFiles.AsNoTracking().SingleAsync(e => e.Id == expected.Id, Token));
            (export.GuideId, export.RequestedByUserId, export.Format.ToString(), export.Status.ToString()).Should()
                .Be((expected.GuideId, expected.RequestedByUserId, expected.Format, expected.Status));
            if (expected.BlobKey is not null)
            {
                (await app.Sha256Async(export.BlobKey!)).Should().Be(Manifest.BlobSha256[expected.BlobKey], "the exported file should be unchanged");
            }
        }
    }
}
