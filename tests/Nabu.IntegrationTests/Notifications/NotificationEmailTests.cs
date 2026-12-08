using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Guides;
using Nabu.Core.Notifications;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Notifications;

/// <summary>
/// COL-06 and NFR-08 (ADR 0041): notifications are emailed at once, in a daily digest at the digest hour where each
/// person is, or never, as each person chooses per type. Every email links to "Manage notifications". Each test has a
/// server of its own, so it can move its clock.
/// </summary>
public sealed class NotificationEmailTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Title = "Expenses & <Travel>";

    // 22:00 UTC on 14 January 2027: 07:00 on the 15th in Tokyo, 17:00 on the 14th in New York.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 1, 14, 22, 0, 0, TimeSpan.Zero));
    private NabuAppFactory _factory = null!;
    private Guid _workspaceId;

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        _factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(_clock));
        await _factory.CreateOwnerOfNewWorkspaceAsync("olive@example.com", "Acme");
        _workspaceId = await _factory.WorkspaceIdAsync("Acme");
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_mention_is_emailed_at_once_with_the_comment_a_link_to_it_and_a_manage_link()
    {
        var ed = await _factory.AddMemberAsync(_workspaceId, "ed@example.com", WorkspaceRole.Editor);
        var eve = await _factory.AddMemberAsync(_workspaceId, "eve@example.com", WorkspaceRole.Editor);
        var guide = await _factory.CreateGuideAsync("ed@example.com", Title);
        await _factory.ShareAsync(guide.Id, "eve@example.com", SharePermission.Edit);

        var comment = await _factory.CommentAsync(guide.Id, ed, "Can you check **step 2**?", null, eve);
        await _factory.RunJobsAsync();

        var email = _factory.Outbox.To("eve@example.com");
        email.Subject.Should().Be($"ed mentioned you in a comment on “{Title}”");
        email.TextBody.Should().Contain("> Can you check step 2? @eve")
            .And.Contain($"Open the comment: https://nabu.test/guides/{guide.Id}#comment-{comment}")
            .And.Contain("Manage notifications: https://nabu.test/Account/Notifications");
        email.HtmlBody.Should().NotContain("<Travel>").And.Contain("Expenses &amp; &lt;Travel&gt;")
            .And.Contain($"href=\"https://nabu.test/guides/{guide.Id}#comment-{comment}\"")
            .And.Contain("href=\"https://nabu.test/Account/Notifications\"");
        (await _factory.NotificationsOfAsync(eve)).Single().EmailedUtc.Should().Be(Now);

        // A comment on Ed's guide waits for the daily digest (its default): nothing yet for Ed.
        _factory.Outbox.AllTo("ed@example.com").Should().BeEmpty();
        (await _factory.NotificationsOfAsync(ed)).Should().BeEmpty("he wrote it");
    }

    [Fact]
    public async Task Each_person_chooses_per_type_whether_it_is_emailed_at_once_in_the_digest_or_never()
    {
        var ed = await _factory.AddMemberAsync(_workspaceId, "ed@example.com", WorkspaceRole.Editor);
        var eve = await _factory.AddMemberAsync(_workspaceId, "eve@example.com", WorkspaceRole.Editor);
        var vic = await _factory.AddMemberAsync(_workspaceId, "vic@example.com", WorkspaceRole.Editor);
        var guide = await _factory.CreateGuideAsync("ed@example.com", Title);
        await _factory.ShareAsync(guide.Id, "eve@example.com", SharePermission.Edit);
        await _factory.ShareAsync(guide.Id, "vic@example.com", SharePermission.Edit);
        await _factory.ChooseEmailAsync(ed, NotificationTypes.CommentOnYourItem, NotificationEmail.Immediately);
        await _factory.ChooseEmailAsync(eve, NotificationTypes.Mention, NotificationEmail.Never);
        await _factory.ChooseEmailAsync(vic, NotificationTypes.Mention, NotificationEmail.DailyDigest);

        await _factory.CommentAsync(guide.Id, vic, "For Eve", null, eve);
        await _factory.CommentAsync(guide.Id, eve, "For Vic", null, vic);
        await _factory.RunJobsAsync();

        _factory.EmailsTo("ed@example.com", "commented on").Should().HaveCount(2, "Ed wants comments on his guides at once");
        _factory.Outbox.AllTo("eve@example.com").Should().BeEmpty("Eve never wants mentions emailed");
        _factory.Outbox.AllTo("vic@example.com").Should().BeEmpty("Vic wants mentions in the digest");

        // The next morning (08:00 UTC is their digest moment): Vic's digest has the mention; Eve's mention stays unsent.
        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 15, 8, 30, 0, TimeSpan.Zero));
        await _factory.RunDigestTaskAsync();

        var digest = _factory.Outbox.To("vic@example.com");
        digest.Subject.Should().Be("1 new notification on Nabu");
        digest.TextBody.Should().Contain($"eve mentioned you in a comment on “{Title}”").And.Contain("> For Vic @vic")
            .And.Contain("Manage notifications: https://nabu.test/Account/Notifications");
        _factory.Outbox.AllTo("eve@example.com").Should().BeEmpty();
        (await _factory.NotificationsOfAsync(eve)).Single().EmailedUtc.Should().BeNull("a notification set to Never is never emailed");
        (await _factory.NotificationsOfAsync(vic)).Single().EmailedUtc.Should().Be(Now);
    }

    [Fact]
    public async Task The_daily_digest_goes_out_once_a_day_at_the_digest_hour_where_each_person_is()
    {
        var ed = await _factory.AddMemberAsync(_workspaceId, "ed@example.com", WorkspaceRole.Editor);
        var ada = await _factory.AddMemberAsync(_workspaceId, "ada@example.com", WorkspaceRole.Editor);
        var ben = await _factory.AddMemberAsync(_workspaceId, "ben@example.com", WorkspaceRole.Editor);
        await _factory.SetTimeZoneAsync(ada, "Asia/Tokyo");
        await _factory.SetTimeZoneAsync(ben, "America/New_York");
        var adas = await _factory.CreateGuideAsync("ada@example.com", "Ada's guide");
        var bens = await _factory.CreateGuideAsync("ben@example.com", "Ben's guide");
        await _factory.ShareAsync(adas.Id, "ed@example.com", SharePermission.Edit);
        await _factory.ShareAsync(bens.Id, "ed@example.com", SharePermission.Edit);

        // 22:00 UTC: 07:00 in Tokyo, before Ada's digest hour; 17:00 in New York, after Ben's digest of the 14th.
        await _factory.CommentAsync(adas.Id, ed, "First for Ada");
        await _factory.CommentAsync(bens.Id, ed, "First for Ben");
        await _factory.RunJobsAsync();
        await _factory.RunDigestTaskAsync();
        Digests().Should().BeEmpty("nobody's digest moment has come since");

        // 08:30 in Tokyo: Ada's digest, once however often the task runs (on one server or several). Ben's waits for
        // 08:00 in New York.
        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 14, 23, 30, 0, TimeSpan.Zero));
        await _factory.RunDigestTaskAsync(runJobs: false);
        await _factory.RunDigestTaskAsync();
        (await _factory.JobsAsync("notification.digest")).Should().ContainSingle();
        _clock.Advance(TimeSpan.FromMinutes(15));
        await _factory.RunDigestTaskAsync();
        Digests().Select(m => m.To).Should().Equal("ada@example.com");
        var first = Digests().Single();
        first.TextBody.Should().Contain("ed commented on “Ada's guide”").And.Contain("Times are in Asia/Tokyo.").And.Contain("15/01/2027 07:00");

        // Something after Ada's digest moment waits for the next day's.
        await _factory.CommentAsync(adas.Id, ed, "Second for Ada");
        await _factory.RunJobsAsync();
        await _factory.RunDigestTaskAsync();
        Digests().Should().ContainSingle();

        // 08:30 in New York on the 15th: Ben's digest. Ada's next one is not due before 08:00 on the 16th in Tokyo.
        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 15, 13, 30, 0, TimeSpan.Zero));
        await _factory.RunDigestTaskAsync();
        Digests().Select(m => m.To).Should().Equal("ada@example.com", "ben@example.com");
        Digests()[1].TextBody.Should().Contain("ed commented on “Ben's guide”").And.Contain("Times are in America/New York.");

        // 08:30 on the 16th in Tokyo: Ada's next digest, with only what came since.
        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 15, 23, 30, 0, TimeSpan.Zero));
        await _factory.RunDigestTaskAsync();
        var second = Digests().Where(m => m.To == "ada@example.com").ToList();
        second.Should().HaveCount(2);
        second[1].TextBody.Should().Contain("Second for Ada").And.NotContain("First for Ada");
        (await _factory.NotificationsOfAsync(ada)).Should().OnlyContain(n => n.EmailedUtc != null);
        (await _factory.NotificationsOfAsync(ben)).Should().OnlyContain(n => n.EmailedUtc != null);
    }

    [Fact]
    public async Task A_digest_leaves_out_what_its_person_can_no_longer_open()
    {
        var ed = await _factory.AddMemberAsync(_workspaceId, "ed@example.com", WorkspaceRole.Editor);
        var ada = await _factory.AddMemberAsync(_workspaceId, "ada@example.com", WorkspaceRole.Editor);
        var edsGuide = await _factory.CreateGuideAsync("ed@example.com", "Ed's guide");
        await _factory.ShareAsync(edsGuide.Id, "ada@example.com", SharePermission.Edit);
        var thread = await _factory.CommentAsync(edsGuide.Id, ada, "A question");
        await _factory.CommentAsync(edsGuide.Id, ed, "An answer", thread);
        await _factory.RunJobsAsync();
        await _factory.UnshareAsync(edsGuide.Id, "ada@example.com");

        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 15, 8, 30, 0, TimeSpan.Zero));
        await _factory.RunDigestTaskAsync();

        Digests().Select(m => m.To).Should().Equal(["ed@example.com"], "Ed hears of Ada's comment; Ada's reply is about a guide she can no longer open");
        (await _factory.NotificationsOfAsync(ada)).Single().EmailedUtc.Should().NotBeNull("it is dealt with, so it is not looked at every day");
    }

    private List<Core.Email.EmailMessage> Digests() =>
        [.. _factory.Outbox.Messages.Where(m => m.Subject.EndsWith("on Nabu", StringComparison.Ordinal))];
}
