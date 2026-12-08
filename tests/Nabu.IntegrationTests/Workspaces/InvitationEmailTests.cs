using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Email;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// Acceptance criterion 2: a new owner invites a colleague, the invitation email arrives through SMTP (Mailpit) or
/// Microsoft Graph, and the colleague accepts it.
/// </summary>
public sealed partial class InvitationEmailTests(SqlServerFixture sql, MailpitFixture mailpit) : IClassFixture<MailpitFixture>
{
    [Fact]
    public async Task Invitation_arrives_through_SMTP_and_is_accepted()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Email:Smtp:Host"] = mailpit.Host;
        factory.Settings["Email:Smtp:Port"] = mailpit.SmtpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        var invitee = $"colleague-{Guid.NewGuid():N}@example.com";

        await InviteAsync(owner, invitee);
        await factory.RunJobsAsync();
        (await factory.JobsAsync(Nabu.Infrastructure.Email.SendEmailJob.JobType)).Should().ContainSingle(j => j.Status == Nabu.Core.Jobs.JobStatus.Succeeded);

        using var http = new HttpClient { BaseAddress = mailpit.ApiBase };
        var search = await http.GetStringAsync(new Uri($"search?query=to:{invitee}", UriKind.Relative), TestContext.Current.CancellationToken);
        var id = JsonDocument.Parse(search).RootElement.GetProperty("messages").EnumerateArray().Single().GetProperty("ID").GetString();
        var message = JsonDocument.Parse(await http.GetStringAsync(new Uri($"message/{id}", UriKind.Relative), TestContext.Current.CancellationToken)).RootElement;
        message.GetProperty("Subject").GetString().Should().Be("Olive Owner invited you to Acme on Nabu");

        await AcceptAsync(factory, AcceptLink().Match(message.GetProperty("Text").GetString()!).Value);
    }

    [Fact]
    public async Task Invitation_arrives_through_Microsoft_Graph_and_is_accepted()
    {
        var graph = new FakeGraph(HttpStatusCode.Accepted);
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        graph.Use(factory);
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);

        await InviteAsync(owner, "graph-colleague@example.com");
        await factory.RunJobsAsync();
        (await factory.JobsAsync(Nabu.Infrastructure.Email.SendEmailJob.JobType)).Should().ContainSingle(j => j.Status == Nabu.Core.Jobs.JobStatus.Succeeded);

        var (uri, body) = graph.Requests.Should().ContainSingle().Subject;
        Uri.UnescapeDataString(uri.AbsolutePath).Should().Be("/v1.0/users/sender@nabu.test/sendMail");
        body.Should().Contain("graph-colleague@example.com");
        await AcceptAsync(factory, AcceptLink().Match(body).Value);
    }

    private static async Task InviteAsync(TestBrowser owner, string email)
    {
        await owner.OpenAsync("/w/acme/members");
        var response = await owner.SubmitAsync("form[action*='handler=Invite']", new Dictionary<string, string?> { ["Invite.Email"] = email, ["Invite.Role"] = "Editor" });
        TestBrowser.Location(response).Should().Be("/w/acme/members");
    }

    private static async Task AcceptAsync(NabuAppFactory factory, string absoluteLink)
    {
        absoluteLink.Should().StartWith("https://nabu.test/Invitations/Accept?token=");
        using var colleague = await factory.AcceptAsNewUserAsync(new Uri(absoluteLink).PathAndQuery, "Colleague");
        var home = await colleague.OpenAsync("/");
        home.QuerySelector("h1")!.TextContent.Should().Be("Acme");
        home.QuerySelector("main")!.TextContent.Should().Contain($"({WorkspaceRole.Editor})");
    }

    [GeneratedRegex(@"https://nabu\.test/Invitations/Accept\?token=[A-Za-z0-9_\-]{43}")]
    private static partial Regex AcceptLink();
}
