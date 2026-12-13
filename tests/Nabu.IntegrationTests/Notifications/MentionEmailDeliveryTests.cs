using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Comments;
using Nabu.Core.Notifications;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Email;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Notifications;

/// <summary>
/// COL-02, COL-06 and ADM-10, v0.5 acceptance criterion 9: an @mention, written through the comments API, reaches the
/// person mentioned as an email sent by the real providers: through SMTP to a real mail server (Mailpit), and through
/// Microsoft Graph (a stand-in for graph.microsoft.com that records the sendMail call). Nothing is captured in the test
/// server: the comment goes through the outbox, the notification and the email queue as in production. The daily
/// digest (COL-06) goes out through each provider too.
/// </summary>
public sealed class MentionEmailDeliveryTests(SqlServerFixture sql, MailpitFixture mailpit) : IClassFixture<MailpitFixture>
{
    private const string Title = "Booking travel";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_mention_is_emailed_through_smtp()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Email:Provider"] = "Smtp";
        factory.Settings["Email:Smtp:Host"] = mailpit.Host;
        factory.Settings["Email:Smtp:Port"] = mailpit.SmtpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        factory.Settings["Email:Smtp:Security"] = "None";
        var eve = $"eve-{Guid.NewGuid():N}@example.com";

        var (guideId, commentId) = await MentionAsync(factory, eve);

        using var http = new HttpClient { BaseAddress = mailpit.ApiBase };
        using var found = JsonDocument.Parse(await http.GetStringAsync(new Uri($"search?query=to:{eve}", UriKind.Relative), Ct));
        var summary = found.RootElement.GetProperty("messages").EnumerateArray().Should().ContainSingle().Subject;
        summary.GetProperty("Subject").GetString().Should().Be($"ed mentioned you in a comment on “{Title}”");
        summary.GetProperty("From").GetProperty("Address").GetString().Should().Be("nabu@nabu.test");

        using var message = JsonDocument.Parse(await http.GetStringAsync(new Uri($"message/{summary.GetProperty("ID").GetString()}", UriKind.Relative), Ct));
        message.RootElement.GetProperty("Text").GetString().Should().Contain("> Can you check the receipts?")
            .And.Contain($"https://nabu.test/guides/{guideId}#comment-{commentId}")
            .And.Contain("https://nabu.test/Account/Notifications");
        message.RootElement.GetProperty("HTML").GetString().Should().Contain($"href=\"https://nabu.test/guides/{guideId}#comment-{commentId}\"");
    }

    [Fact]
    public async Task A_mention_is_emailed_through_microsoft_graph()
    {
        var graph = new FakeGraph(HttpStatusCode.Accepted);
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        graph.Use(factory);
        const string eve = "eve@example.com";

        var (guideId, commentId) = await MentionAsync(factory, eve);

        var sent = graph.Requests.Where(r => r.Body.Contains(eve, StringComparison.Ordinal)).Should().ContainSingle().Subject;
        Uri.UnescapeDataString(sent.Uri.AbsolutePath).Should().Be("/v1.0/users/sender@nabu.test/sendMail");
        using var body = JsonDocument.Parse(sent.Body);
        var mail = body.RootElement.GetProperty("Message");
        mail.GetProperty("subject").GetString().Should().Be($"ed mentioned you in a comment on “{Title}”");
        mail.GetProperty("toRecipients")[0].GetProperty("emailAddress").GetProperty("address").GetString().Should().Be(eve);
        mail.GetProperty("body").GetProperty("content").GetString().Should().Contain("Can you check the receipts?")
            .And.Contain($"href=\"https://nabu.test/guides/{guideId}#comment-{commentId}\"");
    }

    [Fact]
    public async Task A_mention_in_the_daily_digest_is_emailed_through_smtp()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Email:Provider"] = "Smtp";
        factory.Settings["Email:Smtp:Host"] = mailpit.Host;
        factory.Settings["Email:Smtp:Port"] = mailpit.SmtpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        factory.Settings["Email:Smtp:Security"] = "None";
        var eve = $"eve-{Guid.NewGuid():N}@example.com";
        using var http = new HttpClient { BaseAddress = mailpit.ApiBase };
        async Task<List<JsonElement>> ToEveAsync()
        {
            using var found = JsonDocument.Parse(await http.GetStringAsync(new Uri($"search?query=to:{eve}", UriKind.Relative), Ct));
            return [.. found.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.Clone())];
        }

        var guideId = await MentionForTheDigestAsync(factory, eve, async () => (await ToEveAsync()).Should().BeEmpty("Eve wants mentions in her digest"));

        var summary = (await ToEveAsync()).Should().ContainSingle().Subject;
        summary.GetProperty("Subject").GetString().Should().Be("1 new notification on Nabu");
        using var message = JsonDocument.Parse(await http.GetStringAsync(new Uri($"message/{summary.GetProperty("ID").GetString()}", UriKind.Relative), Ct));
        message.RootElement.GetProperty("Text").GetString().Should().Contain($"ed mentioned you in a comment on “{Title}”")
            .And.Contain("> For the digest")
            .And.Contain($"https://nabu.test/guides/{guideId}#comment-")
            .And.Contain("Manage notifications: https://nabu.test/Account/Notifications");
        message.RootElement.GetProperty("HTML").GetString().Should().Contain("href=\"https://nabu.test/Account/Notifications\"");
    }

    [Fact]
    public async Task A_mention_in_the_daily_digest_is_emailed_through_microsoft_graph()
    {
        var graph = new FakeGraph(HttpStatusCode.Accepted);
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        graph.Use(factory);
        const string eve = "eve@example.com";
        List<(Uri Uri, string Body)> ToEve() => [.. graph.Requests.Where(r => r.Body.Contains(eve, StringComparison.Ordinal))];

        var guideId = await MentionForTheDigestAsync(factory, eve, () =>
        {
            ToEve().Should().BeEmpty("Eve wants mentions in her digest");
            return Task.CompletedTask;
        });

        var sent = ToEve().Should().ContainSingle().Subject;
        Uri.UnescapeDataString(sent.Uri.AbsolutePath).Should().Be("/v1.0/users/sender@nabu.test/sendMail");
        using var body = JsonDocument.Parse(sent.Body);
        var mail = body.RootElement.GetProperty("Message");
        mail.GetProperty("subject").GetString().Should().Be("1 new notification on Nabu");
        mail.GetProperty("body").GetProperty("content").GetString().Should().Contain("For the digest")
            .And.Contain($"href=\"https://nabu.test/guides/{guideId}#comment-")
            .And.Contain("href=\"https://nabu.test/Account/Notifications\"");
    }

    /// <summary>
    /// Ed mentions Eve, who wants mentions in her daily digest: nothing is sent (checked by <paramref name="nothingYet"/>)
    /// until her digest moment, 08:00 the next morning in her time zone (UTC), when the digest task runs.
    /// </summary>
    private static async Task<Guid> MentionForTheDigestAsync(NabuAppFactory factory, string eve, Func<Task> nothingYet)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2027, 1, 14, 22, 0, 0, TimeSpan.Zero));
        factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(clock));
        var owner = await factory.CreateOwnerOfNewWorkspaceAsync("olive@example.com", "Acme");
        var acme = await factory.WorkspaceIdAsync("Acme");
        var ed = await factory.AddMemberAsync(acme, "ed@example.com", WorkspaceRole.Editor);
        var eveId = await factory.AddMemberAsync(acme, eve, WorkspaceRole.Viewer);
        var guide = await factory.CreateGuideAsync("ed@example.com", Title);
        await factory.GrantAsync(acme, ItemRef.Guide(guide.Id), eveId, AccessLevel.Comment, owner);
        await factory.ChooseEmailAsync(eveId, NotificationTypes.Mention, NotificationEmail.DailyDigest);

        await factory.CommentAsync(guide.Id, ed, "For the digest", null, eveId);
        await factory.RunJobsAsync();
        await nothingYet();

        clock.SetUtcNow(new DateTimeOffset(2027, 1, 15, 8, 30, 0, TimeSpan.Zero));
        await factory.RunDigestTaskAsync();
        return guide.Id;
    }

    /// <summary>Ed, an editor, mentions Eve, who may comment on his guide, in a comment written through the API.</summary>
    private static async Task<(Guid GuideId, Guid CommentId)> MentionAsync(NabuAppFactory factory, string eve)
    {
        var owner = await factory.CreateOwnerOfNewWorkspaceAsync("olive@example.com", "Acme");
        var acme = await factory.WorkspaceIdAsync("Acme");
        await factory.AddMemberAsync(acme, "ed@example.com", WorkspaceRole.Editor);
        var eveId = await factory.AddMemberAsync(acme, eve, WorkspaceRole.Viewer);
        var guide = await factory.CreateGuideAsync("ed@example.com", Title);
        await factory.GrantAsync(acme, ItemRef.Guide(guide.Id), eveId, AccessLevel.Comment, owner);

        using var ed = new TestBrowser(factory);
        TestBrowser.IsRedirect((await ed.SignInAsync("ed@example.com")).StatusCode).Should().BeTrue();
        await ed.OpenAsync("/");
        var response = await ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/comments",
            new { body = $"Can you check the receipts? {MarkdownLite.Mention(eveId, "Eve")}" });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var saved = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        // The comment's event, the notification and the email: each is a job, as the worker would run them.
        await factory.RunJobsAsync();
        return (guide.Id, saved.GetProperty("comment").GetProperty("id").GetGuid());
    }
}
