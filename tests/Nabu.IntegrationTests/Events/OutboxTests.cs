using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Events;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Recordings;

namespace Nabu.IntegrationTests.Events;

/// <summary>Remembers every delivery, and can be told to fail, so tests can watch the outbox deliver.</summary>
public sealed class RecordingSubscriber : IOutboxSubscriber
{
    public ConcurrentQueue<DeliveredEvent> Delivered { get; } = new();

    public int FailuresLeft { get; set; }

    public Task HandleAsync(DeliveredEvent delivered, CancellationToken cancellationToken)
    {
        if (FailuresLeft > 0)
        {
            FailuresLeft--;
            throw new InvalidOperationException("The subscriber is down.");
        }

        Delivered.Enqueue(delivered);
        return Task.CompletedTask;
    }
}

public sealed class OutboxFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public RecordingSubscriber Subscriber { get; } = new();

    public TestBrowser Owner { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Factory.AllowExtension();
        Factory.ServiceOverrides.Add(services => services.AddSingleton<IOutboxSubscriber>(Subscriber));
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory);
    }

    /// <summary>The outbox messages of one type written since <paramref name="since"/>, oldest first.</summary>
    public Task<List<OutboxMessage>> MessagesAsync(string type, DateTime since) =>
        GuideData.QueryAsync(Factory, db => db.OutboxMessages.AsNoTracking().Where(m => m.Type == type && m.OccurredUtc >= since).OrderBy(m => m.OccurredUtc).ToListAsync(TestContext.Current.CancellationToken));

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>ADR 0022: domain events are written with the change they describe and delivered to every subscriber.</summary>
public sealed class OutboxTests(OutboxFixture app) : IClassFixture<OutboxFixture>
{
    private const string Owner = "owner@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_change_writes_its_event_with_who_did_it_and_where()
    {
        var since = DateTime.UtcNow;
        var guide = await app.Factory.CreateGuideAsync(Owner, "Delete me");
        app.Owner.Client.DefaultRequestHeaders.UserAgent.ParseAdd("NabuTests/1.0");

        (await app.Owner.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var message = (await app.MessagesAsync("guide.deleted", since)).Should().ContainSingle().Subject;
        var ownerId = await app.Factory.UserIdAsync(Owner);
        message.ActorUserId.Should().Be(ownerId);
        message.WorkspaceId.Should().Be(await app.Factory.WorkspaceIdAsync("Acme"));
        message.UserAgent.Should().Be("NabuTests/1.0");
        var payload = JsonDocument.Parse(message.PayloadJson).RootElement;
        payload.GetProperty("guideId").GetGuid().Should().Be(guide.Id);
        payload.GetProperty("title").GetString().Should().Be("Delete me");
        (await app.Factory.JobsAsync(DispatchOutboxMessage.JobType)).Should().Contain(j => j.PayloadJson.Contains(message.Id.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_change_that_is_refused_writes_no_event()
    {
        var guide = await app.Factory.CreateGuideAsync(Owner, "Conflicted");
        var since = DateTime.UtcNow;

        var stale = await app.Owner.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion = "AAAAAAAAB9E=", title = "Lost update" });

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await app.MessagesAsync("guide.updated", since)).Should().BeEmpty("nothing was saved, so nothing happened");
    }

    [Fact]
    public async Task The_same_event_raised_twice_in_a_retried_transaction_is_written_once()
    {
        var guideId = Guid.NewGuid();
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var events = scope.ServiceProvider.GetRequiredService<IDomainEvents>();
            events.Raise(new StepsReordered(guideId));
            events.Raise(new StepsReordered(guideId));
            await scope.ServiceProvider.GetRequiredService<NabuDbContext>().SaveChangesAsync(Token);
        }

        var written = await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.CountAsync(m => m.Type == "steps.reordered" && m.PayloadJson.Contains(guideId.ToString()), Token));
        written.Should().Be(1);
    }

    [Fact]
    public async Task Events_are_delivered_once_and_marked_delivered_even_when_a_subscriber_fails_first()
    {
        await app.Factory.RunJobsAsync();
        var since = DateTime.UtcNow;
        var guide = await app.Factory.CreateGuideAsync(Owner, "Published later");

        // Publishing raises two events (status changed, published); the subscriber fails once for each.
        app.Subscriber.FailuresLeft = 2;
        var current = await (await app.Owner.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}")).Content.ReadFromJsonAsync<JsonElement>(Token);
        (await app.Owner.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}", new { rowVersion = current.GetProperty("rowVersion").GetString(), status = "Published" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await app.Factory.RunJobsAsync();
        var published = (await app.MessagesAsync("guide.published", since)).Should().ContainSingle().Subject;
        published.DispatchedUtc.Should().BeNull("the subscriber failed, so the delivery is retried later");

        await GuideData.ExecuteAsync(app.Factory, async db => await db.Jobs
            .Where(j => j.Type == DispatchOutboxMessage.JobType && j.Status == Core.Jobs.JobStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.RunAfterUtc, DateTime.UtcNow.AddMinutes(-1)), Token));
        await app.Factory.RunJobsAsync();

        (await app.MessagesAsync("guide.published", since)).Single().DispatchedUtc.Should().NotBeNull();
        app.Subscriber.Delivered.Where(d => d.MessageId == published.Id).Should().ContainSingle()
            .Which.Event.Should().BeOfType<GuidePublished>().Which.GuideId.Should().Be(guide.Id);
        (await app.MessagesAsync("guide.status_changed", since)).Should().ContainSingle();
    }

    [Fact]
    public async Task Sign_ins_failed_sign_ins_and_sign_outs_are_recorded_without_the_address_typed()
    {
        var since = DateTime.UtcNow;
        using var member = await app.Owner.AddMemberAsync(app.Factory, "signin@example.com", WorkspaceRole.Viewer);
        var memberId = await app.Factory.UserIdAsync("signin@example.com");

        using var browser = new TestBrowser(app.Factory);
        await browser.SignInAsync("signin@example.com", "Wrong-password-1");
        await browser.SignInAsync("nobody-at-all@example.com", "Wrong-password-1");
        (await browser.SignInAsync("signin@example.com")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        await browser.OpenAsync("/");
        await browser.SubmitAsync("form[action*='Logout']");

        var failed = await app.MessagesAsync("user.sign_in_failed", since);
        failed.Should().HaveCount(2);
        failed[0].ActorUserId.Should().Be(memberId);
        JsonDocument.Parse(failed[0].PayloadJson).RootElement.GetProperty("reason").GetString().Should().Be(UserSignInFailed.InvalidCredentials);
        failed[1].ActorUserId.Should().BeNull("an address without an account is nobody's");
        failed.Should().AllSatisfy(m => m.PayloadJson.Should().NotContain("@example.com", "the address typed is never recorded"));

        (await app.MessagesAsync("user.signed_in", since)).Should().Contain(m => m.ActorUserId == memberId && m.PayloadJson.Contains("\"method\":\"password\"", StringComparison.Ordinal));
        (await app.MessagesAsync("user.signed_out", since)).Should().Contain(m => m.ActorUserId == memberId);
        (await app.MessagesAsync("user.created", since)).Should().Contain(m => m.ActorUserId == memberId && m.PayloadJson.Contains("\"source\":\"invitation\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Membership_changes_are_recorded()
    {
        var since = DateTime.UtcNow;
        using var member = await app.Owner.AddMemberAsync(app.Factory, "member@example.com", WorkspaceRole.Viewer);
        var memberId = await app.Factory.UserIdAsync("member@example.com");
        await app.Owner.InviteAsync(app.Factory, "later@example.com", WorkspaceRole.Editor);

        await app.Owner.OpenAsync("/Workspace/Members");
        (await app.Owner.SubmitAsync(app.Owner.FormNear("form[action*='handler=ChangeRole']", "member@example.com"), new Dictionary<string, string?> { ["role"] = "Editor" }))
            .StatusCode.Should().Be(HttpStatusCode.Redirect);
        await app.Owner.OpenAsync("/Workspace/Members");
        (await app.Owner.SubmitAsync(app.Owner.FormNear("form[action*='handler=Remove']", "member@example.com"))).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await app.MessagesAsync("member.invited", since)).Where(m => m.PayloadJson.Contains("member@example.com", StringComparison.Ordinal) || m.PayloadJson.Contains("later@example.com", StringComparison.Ordinal))
            .Should().HaveCount(2);
        (await app.MessagesAsync("member.joined", since)).Should().ContainSingle(m => m.PayloadJson.Contains(memberId.ToString(), StringComparison.Ordinal));
        var changed = (await app.MessagesAsync("member.role_changed", since)).Should().ContainSingle().Subject;
        JsonDocument.Parse(changed.PayloadJson).RootElement.GetProperty("role").GetString().Should().Be("Editor");
        (await app.MessagesAsync("member.removed", since)).Should().ContainSingle(m => m.PayloadJson.Contains(memberId.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sharing_links_and_exports_are_recorded()
    {
        var since = DateTime.UtcNow;
        using var reader = await app.Owner.AddMemberAsync(app.Factory, "reader@example.com", WorkspaceRole.Viewer);
        var readerId = await app.Factory.UserIdAsync("reader@example.com");
        var guide = await app.Factory.CreateGuideAsync(Owner, "Shared around");

        (await app.Owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/shares/{readerId}", new { permission = "View" })).IsSuccessStatusCode.Should().BeTrue();
        (await app.Owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/shares/{readerId}", new { permission = "View" })).IsSuccessStatusCode.Should().BeTrue();
        (await app.Owner.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}/shares/{readerId}")).IsSuccessStatusCode.Should().BeTrue();
        (await app.Owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" })).IsSuccessStatusCode.Should().BeTrue();
        (await app.Owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Workspace" })).IsSuccessStatusCode.Should().BeTrue();
        (await app.Owner.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}/link")).IsSuccessStatusCode.Should().BeTrue();
        (await app.Owner.RequestExportAsync(guide.Id, "Markdown")).StatusCode.Should().Be(HttpStatusCode.Accepted);

        (await app.MessagesAsync("share.created", since)).Should().ContainSingle("sharing again with the same permission changes nothing");
        (await app.MessagesAsync("share.removed", since)).Should().ContainSingle();
        var links = await app.MessagesAsync("link.changed", since);
        links.Should().HaveCount(2);
        JsonDocument.Parse(links[1].PayloadJson).RootElement.GetProperty("previousAccess").GetString().Should().Be("Anyone");
        (await app.MessagesAsync("link.revoked", since)).Should().ContainSingle();
        (await app.MessagesAsync("export.requested", since)).Should().ContainSingle(m => m.PayloadJson.Contains("\"format\":\"Markdown\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_recorded_guide_and_its_edits_are_recorded()
    {
        var since = DateTime.UtcNow;
        using var extension = app.Factory.BearerClient(await app.Factory.AccessTokenAsync(app.Owner));
        var recording = await Recorder.RecordGuideAsync(app.Factory, extension, Recorder.Navigate(1), Recorder.Click(2, "Save", "#save"));
        var guideId = recording.GuideId!.Value;
        var created = (await app.MessagesAsync("guide.created", since)).Should().ContainSingle(m => m.PayloadJson.Contains(guideId.ToString(), StringComparison.Ordinal)).Subject;
        created.PayloadJson.Should().Contain("\"source\":\"recording\"");

        var guide = await (await app.Owner.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guideId}")).Content.ReadFromJsonAsync<JsonElement>(Token);
        var step = guide.GetProperty("steps")[0];
        (await app.Owner.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guideId}/steps/{step.GetProperty("id").GetGuid()}", new
        {
            rowVersion = step.GetProperty("rowVersion").GetString(),
            instructionHtml = "<p>Click <strong>Save</strong> now.</p>",
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var edited = (await app.MessagesAsync("step.edited", since)).Should().ContainSingle().Subject;
        JsonDocument.Parse(edited.PayloadJson).RootElement.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).Should().Equal(StepFields.Text);
    }

    [Fact]
    public async Task Delivered_events_are_removed_after_the_retention_period()
    {
        var old = new OutboxMessage { Type = "steps.reordered", PayloadJson = "{}", OccurredUtc = DateTime.UtcNow.AddDays(-30), DispatchedUtc = DateTime.UtcNow.AddDays(-30) };
        var waiting = new OutboxMessage { Type = "steps.reordered", PayloadJson = "{}", OccurredUtc = DateTime.UtcNow.AddDays(-30) };
        await GuideData.ExecuteAsync(app.Factory, db =>
        {
            db.OutboxMessages.AddRange(old, waiting);
            return Task.CompletedTask;
        });

        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            foreach (var task in scope.ServiceProvider.GetServices<Core.Jobs.IMaintenanceTask>().OfType<OutboxCleanupTask>())
            {
                await task.RunAsync(Token);
            }
        }

        var left = await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.Where(m => m.Id == old.Id || m.Id == waiting.Id).Select(m => m.Id).ToListAsync(Token));
        left.Should().Equal(waiting.Id);
    }
}
