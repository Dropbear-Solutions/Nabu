using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Accounts;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// USR-11 (ADR 0034): every workspace has a slug made from its name, unique on the server: new workspaces when they are
/// made, workspaces from before when the server starts, safely with several servers at once.
/// </summary>
public sealed partial class WorkspaceSlugAssignmentTests(OwnerFixture app, SqlServerFixture sql) : IClassFixture<OwnerFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task New_workspaces_get_a_slug_from_their_name_unique_on_the_server()
    {
        (await SlugOfOwnerAsync("owner@example.com")).Should().Be("acme", "set-up gave the first workspace its slug when it made it");

        await using var scope = app.Factory.Services.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        (await accounts.RegisterAsync("ACME!", "Second Acme", "second@acme.example", AccountScenarios.Password, Ct)).Succeeded.Should().BeTrue();
        (await accounts.RegisterAsync("Acme", "Third Acme", "third@acme.example", AccountScenarios.Password, Ct)).Succeeded.Should().BeTrue();
        (await accounts.RegisterAsync("Ærø Café", "Erik", "erik@aero.example", AccountScenarios.Password, Ct)).Succeeded.Should().BeTrue();

        (await SlugOfOwnerAsync("second@acme.example")).Should().Be("acme-2");
        (await SlugOfOwnerAsync("third@acme.example")).Should().Be("acme-3");
        (await SlugOfOwnerAsync("erik@aero.example")).Should().Be("aero-cafe");
    }

    [Fact]
    public async Task Workspaces_from_before_get_a_slug_when_the_server_starts()
    {
        var database = SqlServerFixture.NewDatabaseName();
        await using (var before = new NabuAppFactory(sql.ConnectionStringFor(database)))
        {
            _ = before.Server;
            await GuideData.ExecuteAsync(before, db =>
            {
                var start = DateTime.UtcNow.AddYears(-1);
                foreach (var (name, i) in new[] { "Umbrella", "Umbrella", "Новый отдел", "New", "Workspace" }.Select((n, i) => (n, i)))
                {
                    db.Workspaces.Add(new Workspace { Name = name, CreatedUtc = start.AddDays(i) });
                }

                return Task.CompletedTask;
            });
        }

        // The next start gives each workspace its slug, the oldest of a name first.
        await using var after = new NabuAppFactory(sql.ConnectionStringFor(database));
        _ = after.Server;
        var slugs = await GuideData.QueryAsync(after, db => db.Workspaces.AsNoTracking().OrderBy(w => w.CreatedUtc).Select(w => w.Slug).ToListAsync(Ct));

        slugs.Should().Equal("umbrella", "umbrella-2", "workspace", "new-2", "workspace-2");
        after.Logs.AllText.Should().Contain("Gave 5 workspace(s) from an earlier version an address");
    }

    [Fact]
    public async Task Several_servers_giving_slugs_at_once_never_give_one_twice()
    {
        var database = SqlServerFixture.NewDatabaseName();
        await using var factory = new NabuAppFactory(sql.ConnectionStringFor(database));
        _ = factory.Server;
        await GuideData.ExecuteAsync(factory, db =>
        {
            for (var i = 0; i < 24; i++)
            {
                db.Workspaces.Add(new Workspace { Name = i % 2 == 0 ? "Wayne Enterprises" : "Wayne  enterprises!", CreatedUtc = DateTime.UtcNow.AddMinutes(i) });
            }

            return Task.CompletedTask;
        });

        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<WorkspaceSlugs>().AssignMissingAsync(Ct);
        }));

        var slugs = await GuideData.QueryAsync(factory, db => db.Workspaces.AsNoTracking().Select(w => w.Slug).ToListAsync(Ct));
        slugs.Should().HaveCount(24).And.OnlyHaveUniqueItems().And.OnlyContain(s => s != null && SafeSlug().IsMatch(s));
        slugs.Should().BeEquivalentTo(["wayne-enterprises", .. Enumerable.Range(2, 23).Select(n => $"wayne-enterprises-{n}")]);
    }

    [Fact]
    public async Task Workspaces_made_at_the_same_moment_with_the_same_name_get_different_slugs()
    {
        var emails = Enumerable.Range(1, 6).Select(i => $"piper{i}@piedpiper.example").ToList();

        var results = await Task.WhenAll(emails.Select(async email =>
        {
            await using var scope = app.Factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AccountService>().RegisterAsync("Pied Piper", "Richard", email, AccountScenarios.Password, Ct);
        }));

        results.Should().OnlyContain(r => r.Succeeded);
        var slugs = new List<string?>();
        foreach (var email in emails)
        {
            slugs.Add(await SlugOfOwnerAsync(email));
        }

        slugs.Should().BeEquivalentTo(["pied-piper", .. Enumerable.Range(2, 5).Select(n => $"pied-piper-{n}")]);
    }

    private Task<string?> SlugOfOwnerAsync(string email) =>
        GuideData.QueryAsync(app.Factory, db => (from m in db.WorkspaceMembers
                                                 join u in db.Users on m.UserId equals u.Id
                                                 join w in db.Workspaces on m.WorkspaceId equals w.Id
                                                 where u.Email == email
                                                 select w.Slug).SingleAsync(Ct));

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SafeSlug();
}
