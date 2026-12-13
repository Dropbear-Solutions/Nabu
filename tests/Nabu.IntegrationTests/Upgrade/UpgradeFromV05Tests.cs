using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Upgrade;

/// <summary>
/// DEP-13 (ADR 0021, amended): an install as v0.5 left it, upgraded. v0.5 was never tagged, and its code is not in this
/// repository's history, so there is no baseline made by v0.5's own code as there is for v0.1. This builds the nearest
/// thing: the v0.1 baseline restored and upgraded with this repository's migrations only as far as v0.5's last one,
/// as a v0.1 install upgraded to v0.5 was, then given what v0.5 added, in v0.5's tables (a team, a Restricted shared
/// folder granted to it holding a guide, a tag, a comment and a favourite). The current application then starts on it,
/// which applies every later migration.
/// </summary>
public sealed class UpgradedFromV05Fixture(SqlServerFixture sql) : IAsyncLifetime
{
    /// <summary>v0.5's last migration (M11); M12 and M13 added none, and <c>Callouts</c> (M14) is the first after it.</summary>
    public const string V05LastMigration = "20261207150857_RecordingApiV11";

    public static readonly Guid Acme = Guid.Parse("01a24e13-cac4-7f2d-9a0f-7fadc089eb26");
    public static readonly Guid OwnerId = Guid.Parse("01a24e13-ca2f-7cc8-aab6-f06589bc45bf");
    public static readonly Guid EdId = Guid.Parse("01a24e13-cda4-7d0d-bfc6-76f820a01763");
    public static readonly Guid VicId = Guid.Parse("01a24e13-cea2-7230-b346-d45343fa2bf4");

    /// <summary>"Submit a travel expense": Ed's, published, private to him in v0.1, moved into the Handbook in v0.5.</summary>
    public static readonly Guid TravelExpense = Guid.Parse("01a24e13-d533-76fb-8df8-9e47e0c91554");

    public static readonly Guid Support = Guid.Parse("0193f0a0-5a00-7000-8000-000000000001");
    public static readonly Guid Handbook = Guid.Parse("0193f0a0-5a00-7000-8000-000000000002");
    public static readonly Guid ExpensesTag = Guid.Parse("0193f0a0-5a00-7000-8000-000000000003");
    public static readonly Guid Comment = Guid.Parse("0193f0a0-5a00-7000-8000-000000000004");
    public const string CommentBody = "Receipts over 50 need a manager's approval.";

    /// <summary>
    /// SEC-08 (ADR 0084): the owner's personal access token for Acme, made in v0.5 with the guide scopes, which reached
    /// pages then, and the admin scope under its former name.
    /// </summary>
    public static readonly Guid OwnerTokenId = Guid.Parse("0193f0a0-5a00-7000-8000-000000000005");

    public static readonly NewApiTokenSecret OwnerToken = ApiTokenSecret.Create(ApiTokenKind.Personal);

    private readonly Dictionary<string, TestBrowser> _browsers = [];

    public BaselineManifest Manifest { get; private set; } = null!;

    public NabuAppFactory Factory { get; private set; } = null!;

    /// <summary>The migrations the v0.5 database had.</summary>
    public IReadOnlyList<string> V05Migrations { get; private set; } = [];

    /// <summary>Row counts of every table of the v0.5 database, with its v0.5 data.</summary>
    public IReadOnlyDictionary<string, long> V05Rows { get; private set; } = new Dictionary<string, long>();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var folder = Baseline.Folder(V01BaselineGenerator.Version);
        Manifest = Baseline.ReadManifest(folder);
        var connectionString = await Baseline.RestoreAsync(sql, folder);

        var options = new DbContextOptionsBuilder<NabuDbContext>().UseSqlServer(connectionString, o => o.CommandTimeout(300)).Options;
        await using (var db = new NabuDbContext(options))
        {
            await db.GetService<IMigrator>().MigrateAsync(V05LastMigration, Token);
            V05Migrations = [.. await db.Database.GetAppliedMigrationsAsync(Token)];
        }

        await V05DataAsync(connectionString);
        V05Rows = await Baseline.TableRowsAsync(connectionString);

        Factory = new NabuAppFactory(connectionString);
        Factory.Settings["Storage:Encryption:Enabled"] = "true";
        Factory.Settings["Storage:Encryption:Key"] = Manifest.StorageKey;
        Baseline.ExtractBlobs(folder, Factory.BlobRoot);

        // Starting the server applies the migrations after v0.5's (DEP-05).
        _ = Factory.Server;
    }

    /// <summary>A browser signed in as <paramref name="email"/> with the baseline's password.</summary>
    public async Task<TestBrowser> BrowserAsync(string email)
    {
        if (!_browsers.TryGetValue(email, out var browser))
        {
            browser = new TestBrowser(Factory);
            var response = await browser.SignInAsync(email, Manifest.Password);
            response.StatusCode.Should().Be(HttpStatusCode.Redirect, $"{email} should still sign in with their password");
            TestBrowser.Location(response).Should().NotContain("Login", $"{email} should be signed in");
            _browsers[email] = browser;
        }

        return browser;
    }

    public async Task<T> QueryAsync<T>(Func<NabuDbContext, Task<T>> query)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NabuDbContext>());
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        if (Factory is not null)
        {
            await Factory.DisposeAsync();
        }
    }

    /// <summary>
    /// What v0.5 added, as its tables held it (ADR 0025, ADR 0040): the team Support (Vic), the Restricted shared folder
    /// Handbook granted to it to view, Ed's travel expense guide moved there, tagged Expenses, with Ed's comment and Vic's
    /// favourite; and the owner's token for scripts (ADR 0037).
    /// </summary>
    private static async Task V05DataAsync(string connectionString)
    {
        var path = "/" + Handbook.ToString("N") + "/";
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Token);
        await using var command = new SqlCommand(
            """
            DECLARE @now datetime2 = SYSUTCDATETIME();
            INSERT INTO [Teams] ([Id], [WorkspaceId], [Name], [CreatedByUserId], [CreatedUtc])
                VALUES (@team, @acme, N'Support', @owner, @now);
            INSERT INTO [TeamMembers] ([TeamId], [UserId], [AddedUtc]) VALUES (@team, @vic, @now);
            INSERT INTO [Folders] ([Id], [WorkspaceId], [ParentId], [Name], [Path], [BoundaryPath], [Kind], [IsRestricted],
                    [OwnerUserId], [RequiredApprovals], [CreatedByUserId], [CreatedUtc], [DeletedUtc], [TrashEntryId])
                VALUES (@handbook, @acme, NULL, N'Handbook', @path, @path, 0, 1, NULL, 0, @owner, @now, NULL, NULL);
            INSERT INTO [Grants] ([Id], [WorkspaceId], [ItemType], [ItemId], [PrincipalType], [PrincipalId], [Level], [CreatedByUserId], [CreatedUtc])
                VALUES (NEWID(), @acme, 0, @handbook, 1, @team, 1, @owner, @now);
            UPDATE [Guides] SET [FolderId] = @handbook WHERE [Id] = @guide;
            INSERT INTO [Tags] ([Id], [WorkspaceId], [Name], [NormalizedName], [Colour], [CreatedByUserId], [CreatedUtc])
                VALUES (@tag, @acme, N'Expenses', N'EXPENSES', NULL, @owner, @now);
            INSERT INTO [ItemTags] ([TagId], [ItemType], [ItemId]) VALUES (@tag, 1, @guide);
            INSERT INTO [Comments] ([Id], [WorkspaceId], [ItemType], [ItemId], [StepId], [ThreadId], [AuthorId], [Body], [CreatedUtc])
                VALUES (@comment, @acme, 1, @guide, NULL, NULL, @ed, @body, @now);
            INSERT INTO [Favourites] ([UserId], [ItemType], [ItemId], [CreatedUtc]) VALUES (@vic, 1, @guide, @now);
            INSERT INTO [ApiTokens] ([Id], [Kind], [UserId], [WorkspaceId], [Name], [Prefix], [TokenHash], [Scopes], [CreatedByUserId], [CreatedUtc], [ExpiresUtc], [LastUsedUtc], [RevokedUtc])
                VALUES (@token, 0, @owner, @acme, N'Nightly sync', @tokenPrefix, @tokenHash, 'guides:read guides:write workspace:admin', @owner, @now, DATEADD(day, 90, @now), NULL, NULL);
            """,
            connection);
        command.Parameters.AddWithValue("@team", Support);
        command.Parameters.AddWithValue("@acme", Acme);
        command.Parameters.AddWithValue("@owner", OwnerId);
        command.Parameters.AddWithValue("@vic", VicId);
        command.Parameters.AddWithValue("@ed", EdId);
        command.Parameters.AddWithValue("@handbook", Handbook);
        command.Parameters.AddWithValue("@path", path);
        command.Parameters.AddWithValue("@guide", TravelExpense);
        command.Parameters.AddWithValue("@tag", ExpensesTag);
        command.Parameters.AddWithValue("@comment", Comment);
        command.Parameters.AddWithValue("@body", CommentBody);
        command.Parameters.AddWithValue("@token", OwnerTokenId);
        command.Parameters.AddWithValue("@tokenPrefix", OwnerToken.Prefix);
        command.Parameters.AddWithValue("@tokenHash", OwnerToken.Hash);
        await command.ExecuteNonQueryAsync(Token);
    }
}

/// <summary>
/// DEP-13, ADR 0021: an install as v0.5 left it upgrades to this version with no data loss and no change to who can see
/// what. See <see cref="UpgradedFromV05Fixture"/> for how the v0.5 install is made.
/// </summary>
[Trait("Category", "Upgrade")]
public sealed class UpgradeFromV05Tests(UpgradedFromV05Fixture app) : IClassFixture<UpgradedFromV05Fixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_migration_is_applied_on_top_of_the_v0_5_ones()
    {
        app.V05Migrations[^1].Should().Be(UpgradedFromV05Fixture.V05LastMigration);
        var (applied, known) = await app.QueryAsync(async db => (
            (await db.Database.GetAppliedMigrationsAsync(Token)).ToList(),
            db.Database.GetMigrations().ToList()));

        applied.Should().Equal(known);
        applied.Take(app.V05Migrations.Count).Should().Equal(app.V05Migrations);
    }

    [Fact]
    public async Task No_table_of_the_v0_5_database_loses_a_row()
    {
        var rows = await Baseline.TableRowsAsync(app.Factory.ConnectionString);
        foreach (var (table, count) in app.V05Rows)
        {
            rows.Should().ContainKey(table, $"the {table} table of v0.5 should still be there");
            rows[table].Should().BeGreaterThanOrEqualTo(count, $"the {table} table should keep every row it had in v0.5");
        }

        app.V05Rows["Teams"].Should().BeGreaterThan(0, "the v0.5 data should be in the tables counted");
    }

    [Fact]
    public async Task The_team_s_grant_on_a_Restricted_folder_still_decides_who_sees_its_guide()
    {
        // Owner (Ed) and Admin (Ada) manage it; Vic views it through the Support team; Eve, an Editor outside the team,
        // does not see it, as the Handbook is Restricted.
        (string Email, string Permission)[] expected =
        [
            ("ed@example.com", "Manage"),
            ("ada@example.com", "Manage"),
            ("vic@example.com", "View"),
            ("eve@example.com", "None"),
        ];
        foreach (var (email, permission) in expected)
        {
            var browser = await app.BrowserAsync(email);
            var response = await browser.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{UpgradedFromV05Fixture.TravelExpense}");
            var actual = response.StatusCode == HttpStatusCode.NotFound
                ? "None"
                : (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("permission").GetString();
            actual.Should().Be(permission, $"{email} on the guide in the Handbook");
        }
    }

    [Fact]
    public async Task Folders_teams_tags_comments_and_favourites_are_kept()
    {
        var guide = await app.QueryAsync(db => db.Guides.AsNoTracking().SingleAsync(g => g.Id == UpgradedFromV05Fixture.TravelExpense, Token));
        guide.FolderId.Should().Be(UpgradedFromV05Fixture.Handbook);
        guide.Language.Should().Be("en-AU", "a guide's language is its owner's, Ed's (L10N-03)");

        var folder = await app.QueryAsync(db => db.Folders.AsNoTracking().SingleAsync(f => f.Id == UpgradedFromV05Fixture.Handbook, Token));
        folder.Name.Should().Be("Handbook");
        folder.IsRestricted.Should().BeTrue();
        folder.Kind.Should().Be(FolderKind.Shared);
        folder.RequiredApprovals.Should().Be(0, "a v0.5 folder needs no approvals (COL-04)");

        var members = await app.QueryAsync(db => db.TeamMembers.AsNoTracking().Where(m => m.TeamId == UpgradedFromV05Fixture.Support).Select(m => m.UserId).ToListAsync(Token));
        members.Should().Equal(UpgradedFromV05Fixture.VicId);

        var grant = await app.QueryAsync(db => db.Grants.AsNoTracking().SingleAsync(g => g.ItemType == ItemType.Folder && g.ItemId == UpgradedFromV05Fixture.Handbook, Token));
        grant.PrincipalType.Should().Be(PrincipalType.Team);
        grant.PrincipalId.Should().Be(UpgradedFromV05Fixture.Support);
        grant.Level.Should().Be(AccessLevel.View);

        var tags = await app.QueryAsync(db => (from t in db.ItemTags.AsNoTracking()
                                               join tag in db.Tags.AsNoTracking() on t.TagId equals tag.Id
                                               where t.ItemType == ItemType.Guide && t.ItemId == UpgradedFromV05Fixture.TravelExpense
                                               select tag.Name).ToListAsync(Token));
        tags.Should().Equal("Expenses");

        var comment = await app.QueryAsync(db => db.Comments.AsNoTracking().SingleAsync(c => c.Id == UpgradedFromV05Fixture.Comment, Token));
        comment.Body.Should().Be(UpgradedFromV05Fixture.CommentBody);
        comment.AuthorId.Should().Be(UpgradedFromV05Fixture.EdId);
        comment.ItemId.Should().Be(UpgradedFromV05Fixture.TravelExpense);

        var favourite = await app.QueryAsync(db => db.Favourites.AsNoTracking().AnyAsync(f => f.UserId == UpgradedFromV05Fixture.VicId && f.ItemId == UpgradedFromV05Fixture.TravelExpense, Token));
        favourite.Should().BeTrue("Vic's favourite should still be there");
    }

    [Fact]
    public async Task A_token_made_before_pages_had_scopes_of_their_own_keeps_reaching_pages_and_admin()
    {
        // SEC-08 (ADR 0084): the migration AdminScopeAndPageScopesForGuideTokens gives tokens with the guide scopes the
        // page scopes they reached through them, and stores workspace:admin as admin.
        var scopes = await app.QueryAsync(db => db.ApiTokens.AsNoTracking().Where(t => t.Id == UpgradedFromV05Fixture.OwnerTokenId).Select(t => t.Scopes).SingleAsync(Token));
        scopes.Split(' ').Should().BeEquivalentTo("guides:read", "guides:write", "admin", "pages:read", "pages:write");

        var token = UpgradedFromV05Fixture.OwnerToken.Token;
        (await app.Factory.ApiGetAsync(token, "/api/v1/pages")).StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await app.Factory.ApiAsync(token, HttpMethod.Post, "/api/v1/pages", new { title = "Made after the upgrade" });
        page.StatusCode.Should().Be(HttpStatusCode.Created, await page.Content.ReadAsStringAsync(Token));
        (await app.Factory.ApiGetAsync(token, $"/api/v1/guides/{UpgradedFromV05Fixture.TravelExpense}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.ApiGetAsync(token, "/api/v1/workspace/members")).StatusCode.Should().Be(HttpStatusCode.OK, "admin is the scope workspace:admin became");
    }

    [Fact]
    public async Task Every_word_of_a_v0_5_guide_is_searchable()
    {
        // NFR-03 (ADR 0070): the migration GuideSearchText fills the column search reads for the guides there are.
        var steps = app.Manifest.Guides.Single(g => g.Id == UpgradedFromV05Fixture.TravelExpense).Steps.Where(s => !s.Deleted).ToList();
        await using var connection = new SqlConnection(app.Factory.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new SqlCommand("SELECT [SearchText] FROM [Guides] WHERE [Id] = @id", connection);
        command.Parameters.AddWithValue("@id", UpgradedFromV05Fixture.TravelExpense);
        var text = (string)(await command.ExecuteScalarAsync(Token))!;
        text.Should().Contain("Submit a travel expense");
        foreach (var step in steps.Where(s => s.InstructionText.Length > 0))
        {
            text.Should().Contain(step.InstructionText, "every step's words should be searchable");
        }
    }
}
