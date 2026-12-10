using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.Web.Accounts;

namespace Nabu.IntegrationTests.Audit;

/// <summary>
/// ADM-04 (ADR 0084): a failed sign-in that matches no account (an address no account has, or someone a sign-in
/// provider vouched for whom Nabu turned away) belongs to no workspace. The Owners of the server's workspace read it on
/// the audit page, in the CSV and through the API: the one named by <c>Audit:ServerWorkspace</c>, or else the server's
/// only workspace. Admins, and the Owners of any other workspace, never do. The address typed is never recorded; the
/// address a provider gave is, as the entry's personal data, which erasure clears.
/// </summary>
public sealed class UnmatchedSignInTests(SqlServerFixture sql)
{
    private const string Action = "user.sign_in_failed";
    private const string Typed = "nobody@example.net";
    private const string Stranger = "stranger@fabrikam.com";
    private const string GuesserAddress = "203.0.113.7";
    private const string StrangerAddress = "198.51.100.9";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_Owners_of_the_only_workspace_read_them_on_the_page_in_the_CSV_and_through_the_API_ADM_04()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        var microsoft = factory.UseMicrosoft();
        factory.ServiceOverrides.Add(services => services.AddSingleton<IStartupFilter, TestClientAddress>());
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var acme = await factory.WorkspaceIdAsync("Acme");
        await factory.AddMemberAsync(acme, "ada@example.com", WorkspaceRole.Admin);
        using var ada = new TestBrowser(factory);
        await ada.SignInAsync("ada@example.com");

        // Someone types an address no account has; Microsoft vouches for someone from another organisation, uninvited.
        using var guesser = From(factory, GuesserAddress);
        await guesser.SignInAsync(Typed, "Wrong-password-1");
        using var stranger = From(factory, StrangerAddress);
        await stranger.SignInWithMicrosoftAsync(microsoft, FakeMicrosoftUser.In(FakeMicrosoft.Fabrikam, Stranger));
        (await stranger.MeAsync()).Should().BeNull();
        await factory.RunJobsAsync();

        // The page.
        var page = await owner.OpenAsync($"/w/acme/audit?action={Action}");
        page.QuerySelector("#audit-unmatched").Should().NotBeNull("the Owner is told why these entries are there");
        var rows = page.QuerySelectorAll("#audit-log tbody tr");
        var typed = rows.Should().ContainSingle(r => r.TextContent.Contains(GuesserAddress)).Subject;
        typed.TextContent.Should().Contain("Sign-in failed").And.Contain("Someone not signed in").And.Contain("No account").And.Contain("invalid_credentials");
        var refused = rows.Should().ContainSingle(r => r.TextContent.Contains(StrangerAddress)).Subject;
        refused.TextContent.Should().Contain(Stranger).And.Contain("microsoft").And.Contain("refused").And.Contain("No account");
        page.Body!.TextContent.Should().NotContain(Typed, "the address typed is never recorded");

        // The download.
        var csv = await (await owner.GetAsync($"/w/acme/audit?handler=Csv&action={Action}")).Content.ReadAsStringAsync(Ct);
        csv.Should().Contain($"\"{GuesserAddress}\"").And.Contain($"\"{Stranger}\"").And.Contain($"\"{StrangerAddress}\"").And.NotContain(Typed);

        // The API, a page and the CSV.
        var token = await owner.CreateTokenAsync("SIEM", ["audit:read"]);
        using (var client = factory.BearerClient(token))
        {
            var entries = (await client.GetFromJsonAsync<JsonElement>($"/api/v1/audit?action={Action}", Ct)).GetProperty("entries").EnumerateArray().ToList();
            entries.Should().Contain(e => e.GetProperty("clientIp").GetString() == GuesserAddress && e.GetProperty("targetId").ValueKind == JsonValueKind.Null && e.GetProperty("actorUserId").ValueKind == JsonValueKind.Null);
            entries.Should().Contain(e => e.GetProperty("clientIp").GetString() == StrangerAddress && e.GetProperty("targetName").GetString() == Stranger);
            (await client.GetStringAsync($"/api/v1/audit/csv?action={Action}", Ct)).Should().Contain(GuesserAddress).And.Contain(Stranger).And.NotContain(Typed);
        }

        // An Admin of the same workspace does not run the server.
        var adas = await ada.OpenAsync($"/w/acme/audit?action={Action}");
        adas.QuerySelector("#audit-unmatched").Should().BeNull();
        adas.Body!.TextContent.Should().NotContain(GuesserAddress).And.NotContain(Stranger);
        (await (await ada.GetAsync($"/w/acme/audit?handler=Csv&action={Action}")).Content.ReadAsStringAsync(Ct)).Should().NotContain(GuesserAddress).And.NotContain(Stranger);

        // Invited, the stranger gets an account: the refusal under their address is in their data, and erasing them clears it.
        await owner.InviteAsync(factory, Stranger, WorkspaceRole.Viewer);
        await stranger.SignInWithMicrosoftAsync(microsoft, FakeMicrosoftUser.In(FakeMicrosoft.Fabrikam, Stranger));
        (await stranger.MeAsync())!.Email.Should().Be(Stranger);
        await factory.RunJobsAsync();
        using (var written = new MemoryStream())
        {
            (await PersonalDataCommands.ExportAsync(factory.Services, Stranger, file: null, written, TextWriter.Null)).Should().Be(PersonalDataCommands.Done);
            PersonalDataExport.Json(written.ToArray()).RootElement.GetProperty("auditEntriesAboutThem").EnumerateArray()
                .Should().Contain(e => e.GetProperty("action").GetString() == Action && e.GetProperty("address").GetString() == StrangerAddress);
        }

        (await PersonalDataCommands.EraseAsync(factory.Services, Stranger, confirmed: true, TextWriter.Null)).Should().Be(PersonalDataCommands.Done);
        var erased = (await owner.OpenAsync($"/w/acme/audit?action={Action}")).QuerySelectorAll("#audit-log tbody tr");
        erased.Should().Contain(r => r.TextContent.Contains(GuesserAddress), "only the stranger's data is erased");
        erased.Should().NotContain(r => r.TextContent.Contains(Stranger) || r.TextContent.Contains(StrangerAddress));

        // A second workspace on the server, and no workspace named: nobody reads them any more.
        await factory.CreateOwnerOfNewWorkspaceAsync("mallory@globex.example", "Globex");
        using var mallory = new TestBrowser(factory);
        await mallory.SignInAsync("mallory@globex.example");
        var now = await owner.OpenAsync($"/w/acme/audit?action={Action}");
        now.QuerySelector("#audit-unmatched").Should().BeNull();
        now.Body!.TextContent.Should().NotContain(GuesserAddress, "with several workspaces, one organisation never sees who knocked at another's door");
        (await mallory.OpenAsync($"/w/globex/audit?action={Action}")).Body!.TextContent.Should().NotContain(GuesserAddress);
    }

    [Fact]
    public async Task The_operator_names_the_workspace_whose_Owners_read_them_and_no_other_does_ADM_04()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Audit:ServerWorkspace"] = "Globex";
        factory.ServiceOverrides.Add(services => services.AddSingleton<IStartupFilter, TestClientAddress>());
        using var olive = new TestBrowser(factory);
        await olive.SetupOwnerAsync(factory);
        await factory.CreateOwnerOfNewWorkspaceAsync("mallory@globex.example", "Globex");
        using var mallory = new TestBrowser(factory);
        await mallory.SignInAsync("mallory@globex.example");

        using var guesser = From(factory, GuesserAddress);
        await guesser.SignInAsync(Typed, "Wrong-password-1");
        await factory.RunJobsAsync();

        var globex = await mallory.OpenAsync($"/w/globex/audit?action={Action}");
        globex.QuerySelector("#audit-unmatched").Should().NotBeNull();
        globex.QuerySelectorAll("#audit-log tbody tr").Should().ContainSingle(r => r.TextContent.Contains(GuesserAddress));
        var acme = await olive.OpenAsync($"/w/acme/audit?action={Action}");
        acme.QuerySelector("#audit-unmatched").Should().BeNull();
        acme.Body!.TextContent.Should().NotContain(GuesserAddress, "the first workspace is not the server's because it came first");
    }

    /// <summary>A browser whose requests come from <paramref name="address"/>.</summary>
    private static TestBrowser From(NabuAppFactory factory, string address)
    {
        var browser = new TestBrowser(factory);
        browser.Client.DefaultRequestHeaders.Add(TestClientAddress.Header, address);
        return browser;
    }
}
