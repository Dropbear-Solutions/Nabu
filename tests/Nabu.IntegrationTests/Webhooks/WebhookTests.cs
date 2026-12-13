using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nabu.Core.Jobs;
using Nabu.Core.Webhooks;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Webhooks;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Workspaces;

namespace Nabu.IntegrationTests.Webhooks;

/// <summary>
/// Class fixture for EXT-03: the workspace "Hooks" with its owner Olive, the editor Ed and the admin Ada, "Globex" with
/// its owner Gil, a receiver on 127.0.0.1 (which the server's operator allows, with http, as
/// <c>Webhooks:AllowedPrivateHosts</c> and <c>Webhooks:AllowHttp</c>), and a clock the tests move.
/// </summary>
public sealed class WebhookFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Olive = "olive@hooks.example";
    public const string Ed = "ed@hooks.example";
    public const string Ada = "ada@hooks.example";
    public const string Gil = "gil@globex.example";

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2027, 1, 11, 9, 0, 0, TimeSpan.Zero));

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public WebhookReceiver Receiver { get; private set; } = null!;

    public TestBrowser Owner { get; private set; } = null!;

    public TestBrowser Editor { get; private set; } = null!;

    public TestBrowser Admin { get; private set; } = null!;

    public Guid WorkspaceId { get; private set; }

    public Guid OwnerId { get; private set; }

    public Guid AdminId { get; private set; }

    public Guid GlobexId { get; private set; }

    public Guid GilId { get; private set; }

    /// <summary>Olive's token for webhooks and guides.</summary>
    public string OwnerToken { get; private set; } = null!;

    /// <summary>
    /// Ada's, Ed's and Olive's other tokens, made here because making one needs a recent sign-in and the tests move
    /// the clock on by days (NFR-09, ADR 0073).
    /// </summary>
    public string AdminToken { get; private set; } = null!;

    public string EditorToken { get; private set; } = null!;

    public string GuidesOnlyToken { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Receiver = await WebhookReceiver.StartAsync();
        Factory.Settings["Webhooks:AllowedPrivateHosts:0"] = "127.0.0.1";
        Factory.Settings["Webhooks:AllowHttp"] = "true";
        Factory.ServiceOverrides.Add(services => services.AddSingleton<TimeProvider>(Clock));
        Factory.ServiceOverrides.Add(services => services.AddSingleton<Nabu.Infrastructure.Security.IHostLookup>(new FakeHostLookup()));
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory, Olive, "Hooks");
        Editor = await Owner.AddMemberAsync(Factory, Ed, WorkspaceRole.Editor, "Ed Editor");
        Admin = await Owner.AddMemberAsync(Factory, Ada, WorkspaceRole.Admin, "Ada Admin");
        WorkspaceId = await Factory.WorkspaceIdAsync("Hooks");
        OwnerId = await Factory.UserIdAsync(Olive);
        AdminId = await Factory.UserIdAsync(Ada);
        GilId = await Factory.CreateOwnerOfNewWorkspaceAsync(Gil, "Globex");
        GlobexId = await Factory.WorkspaceIdAsync("Globex");
        // SEC-08 (ADR 0084): made with the admin scope's former name, which still counts as admin.
        OwnerToken = await Owner.CreateTokenAsync("Hooks admin", ["workspace:admin", "guides:read", "guides:write", "pages:read", "pages:write"]);
        AdminToken = await Admin.CreateTokenAsync("Ada's script", ["workspace:admin"]);
        EditorToken = await Editor.CreateTokenAsync("Ed's hooks", ["workspace:admin"]);
        GuidesOnlyToken = await Owner.CreateTokenAsync("Guides only", ["guides:read", "guides:write", "sharing"]);
        await Factory.RunJobsAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        Editor.Dispose();
        Admin.Dispose();
        await Factory.DisposeAsync();
        await Receiver.DisposeAsync();
    }
}

/// <summary>
/// EXT-03 and INT-08 (ADR 0065): webhooks. Owners and Admins add them on the Webhooks page or through the API with the
/// events they want; each gets a signing key shown once. Guides made, changed, published and deleted, and comments, are
/// sent as JSON, signed as Standard Webhooks sign them and in <c>X-Nabu-Signature</c>; a receiver that fails is tried
/// again for a day, then given up on; tests go at once. They reach public addresses only, unless the operator allows a
/// host, checked when connecting, and follow no redirect. Every change is audited; another workspace's webhooks answer
/// 404.
/// </summary>
public sealed class WebhookTests(WebhookFixture app) : IClassFixture<WebhookFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_admin_adds_a_webhook_on_its_page_and_sees_its_key_once()
    {
        var page = await app.Owner.OpenAsync("/w/hooks/webhooks");
        page.QuerySelectorAll("#create-webhook input[name='Input.Events'][checked]").Should().HaveCount(9, "every event is offered, and chosen at first (ADR 0074: four of them about pages)");

        var refused = await app.Owner.SubmitAsync("#create-webhook", new Dictionary<string, string?> { ["Input.Name"] = "Help desk", ["Input.Url"] = "ftp://files.example/in" });
        refused.StatusCode.Should().Be(HttpStatusCode.OK);
        var refusedPage = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await refused.Content.ReadAsStringAsync(Ct));
        refusedPage.QuerySelector("[data-valmsg-for='Input.Url']")!.TextContent.Should().Contain("https://");
        (await app.Factory.QueryAsync(db => db.Webhooks.AnyAsync(w => w.Name == "Help desk", Ct))).Should().BeFalse();

        await app.Owner.OpenAsync("/w/hooks/webhooks");
        var created = await app.Owner.SubmitAsync("#create-webhook", new Dictionary<string, string?>
        {
            ["Input.Name"] = "Help desk",
            ["Input.Url"] = app.Receiver.Url("/page/ok"),
            ["Input.Events"] = "guide.published",
        });
        created.StatusCode.Should().Be(HttpStatusCode.OK);
        created.Headers.CacheControl!.NoStore.Should().BeTrue("the key is in this answer only");
        var secret = await ApiTokenData.SecretInAsync(created);
        secret.Should().StartWith("whsec_");

        var row = await app.Factory.QueryAsync(db => db.Webhooks.AsNoTracking().SingleAsync(w => w.Name == "Help desk", Ct));
        row.WorkspaceId.Should().Be(app.WorkspaceId);
        row.Events.Should().Be("guide.published");
        row.CreatedById.Should().Be(app.OwnerId);
        row.Secret.Should().NotContain(secret["whsec_".Length..], "the key is kept encrypted");

        var list = await app.Owner.OpenAsync("/w/hooks/webhooks");
        list.QuerySelector("#new-secret-value").Should().BeNull("a key is shown only once");
        list.DocumentElement.OuterHtml.Should().NotContain(secret["whsec_".Length..]);
        list.QuerySelector($"#webhook-list tr[data-webhook-id='{row.Id}']")!.TextContent.Should().Contain("Help desk").And.Contain("/page/ok").And.Contain("guide.published");

        var audit = (await app.Factory.AuditAsync(row.Id)).Should().ContainSingle(e => e.Action == "webhook.created").Which;
        audit.ActorUserId.Should().Be(app.OwnerId);
        audit.Details.Should().Contain(new Dictionary<string, string> { ["host"] = "127.0.0.1", ["events"] = "guide.published" });
        audit.Details.Values.Should().NotContain(v => v.Contains("/page/ok", StringComparison.Ordinal), "only the host of an address is recorded");

        // Its own page, and deleting it there.
        var own = await app.Owner.OpenAsync($"/w/hooks/webhooks/{row.Id}");
        own.QuerySelector("h1")!.TextContent.Should().Be("Help desk");
        own.QuerySelector("#no-deliveries").Should().NotBeNull();
        var deleted = await app.Owner.SubmitAsync("form[action*='handler=Delete']");
        TestBrowser.Location(deleted).Should().Be("/w/hooks/webhooks");
        (await app.Factory.QueryAsync(db => db.Webhooks.AnyAsync(w => w.Id == row.Id, Ct))).Should().BeFalse();
        (await app.Factory.AuditAsync(row.Id)).Should().Contain(e => e.Action == "webhook.deleted");

        TestBrowser.Location(await app.Editor.GetAsync("/w/hooks/webhooks")).Should().StartWith("/Account/AccessDenied", "webhooks are for owners and admins");
    }

    [Fact]
    public async Task Guide_and_comment_events_are_sent_signed_as_standard_webhooks()
    {
        const string path = "/events/ok";
        var (webhookId, secret) = await AddWebhookAsync("Everything", path, [.. WebhookEvents.All]);
        var guide = await CreateGuideAsync("Booking a room");
        var guideId = guide.GetProperty("id").GetGuid();
        await app.Factory.RunJobsAsync();

        var created = app.Receiver.At(path).Should().ContainSingle().Which;
        created.Header("content-type").Should().StartWith("application/json");
        created.Header("x-nabu-event").Should().Be("guide.created");
        created.Header("user-agent").Should().StartWith("Nabu-Webhooks/");
        created.Header("webhook-timestamp").Should().Be(app.Clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        created.IsSignedWith(secret).Should().BeTrue("the signature is the Standard Webhooks one, under the webhook's key");
        created.Header("x-nabu-signature").Should().MatchRegex("^t=[0-9]+,v1=[0-9a-f]{64}$");
        created.IsNabuSignedWith(secret).Should().BeTrue("X-Nabu-Signature is the hex HMAC of the timestamp and body, under the same key");
        created.IsNabuSignedWith(WebhookSignatures.NewSecret()).Should().BeFalse();
        var body = created.Json;
        body.GetProperty("type").GetString().Should().Be("guide.created");
        body.GetProperty("timestamp").GetDateTime().Should().Be(app.Clock.GetUtcNow().UtcDateTime);
        var data = body.GetProperty("data");
        data.GetProperty("workspace").GetProperty("id").GetGuid().Should().Be(app.WorkspaceId);
        data.GetProperty("workspace").GetProperty("slug").GetString().Should().Be("hooks");
        data.GetProperty("actor").GetProperty("id").GetGuid().Should().Be(app.OwnerId);
        var sent = data.GetProperty("guide");
        sent.GetProperty("id").GetGuid().Should().Be(guideId);
        sent.GetProperty("title").GetString().Should().Be("Booking a room");
        sent.GetProperty("status").GetString().Should().Be("Draft");
        sent.GetProperty("url").GetString().Should().Be($"https://nabu.test/guides/{guideId}");

        // The log has it, under the same id as the message's webhook-id.
        var log = await DeliveriesAsync(webhookId);
        var first = log.Should().ContainSingle().Which;
        first.GetProperty("id").GetString().Should().Be(created.Header("webhook-id"));
        first.GetProperty("status").GetString().Should().Be("Succeeded");
        first.GetProperty("attempts").GetInt32().Should().Be(1);
        first.GetProperty("responseStatus").GetInt32().Should().Be(200);
        first.GetProperty("payload").GetProperty("type").GetString().Should().Be("guide.created");

        // A new title, then publishing, a comment and the trash.
        var renamed = await SendAsync(HttpMethod.Patch, $"/api/v1/guides/{guideId}", new { rowVersion = guide.GetProperty("rowVersion").GetString(), title = "Booking a meeting room" });
        await app.Factory.RunJobsAsync();
        var published = await SendAsync(HttpMethod.Patch, $"/api/v1/guides/{guideId}", new { rowVersion = renamed.GetProperty("rowVersion").GetString(), status = "Published" });
        published.GetProperty("status").GetString().Should().Be("Published");
        await SendAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/comments", new { body = "Is the **room** free on Fridays?" });
        await SendAsync(HttpMethod.Delete, $"/api/v1/guides/{guideId}", null);
        await app.Factory.RunJobsAsync();

        var messages = app.Receiver.At(path);
        messages.Should().HaveCount(6).And.OnlyContain(m => m.IsSignedWith(secret) && m.IsNabuSignedWith(secret));
        messages.Select(m => m.Header("webhook-id")).Should().OnlyHaveUniqueItems();
        var updates = messages.Where(m => m.Header("x-nabu-event") == "guide.updated").Select(m => m.Json.GetProperty("data")).ToList();
        updates.Select(u => string.Join(',', u.GetProperty("changes").EnumerateArray().Select(c => c.GetString()))).Should().BeEquivalentTo(["title", "status"]);
        updates.Should().Contain(u => u.GetProperty("guide").GetProperty("title").GetString() == "Booking a meeting room");
        messages.Should().ContainSingle(m => m.Header("x-nabu-event") == "guide.published")
            .Which.Json.GetProperty("data").GetProperty("guide").GetProperty("status").GetString().Should().Be("Published");
        var comment = messages.Should().ContainSingle(m => m.Header("x-nabu-event") == "comment.added").Which.Json.GetProperty("data").GetProperty("comment");
        comment.GetProperty("text").GetString().Should().Be("Is the room free on Fridays?", "comments are sent as plain text");
        comment.GetProperty("url").GetString().Should().StartWith($"https://nabu.test/guides/{guideId}#comment-");
        messages.Should().ContainSingle(m => m.Header("x-nabu-event") == "guide.deleted")
            .Which.Json.GetProperty("data").GetProperty("guide").GetProperty("inTrash").GetBoolean().Should().BeTrue();

        await DeleteWebhookAsync(webhookId);
    }

    [Fact]
    public async Task Page_events_and_comments_on_pages_are_sent_as_a_guides_are_ADR_0074()
    {
        const string path = "/pages/ok";
        var (webhookId, secret) = await AddWebhookAsync("Pages", path, WebhookEvents.PageCreated, WebhookEvents.PageUpdated, WebhookEvents.PagePublished, WebhookEvents.PageDeleted, WebhookEvents.CommentAdded);
        var page = await SendAsync(HttpMethod.Post, "/api/v1/pages", new { title = "Room rules" });
        var pageId = page.GetProperty("id").GetGuid();
        await app.Factory.RunJobsAsync();

        var created = app.Receiver.At(path).Should().ContainSingle().Which;
        created.Header("x-nabu-event").Should().Be("page.created");
        created.IsSignedWith(secret).Should().BeTrue();
        var data = created.Json.GetProperty("data");
        data.TryGetProperty("guide", out _).Should().BeFalse("a page's event names the page, not a guide");
        var sent = data.GetProperty("page");
        (sent.GetProperty("id").GetGuid(), sent.GetProperty("title").GetString(), sent.GetProperty("status").GetString()).Should().Be((pageId, "Room rules", "Draft"));
        sent.GetProperty("url").GetString().Should().Be($"https://nabu.test/pages/{pageId}");

        // A new title, a block (announced once editing has paused), publishing, a comment on the block, and the trash.
        var renamed = await SendAsync(HttpMethod.Patch, $"/api/v1/pages/{pageId}", new { rowVersion = page.GetProperty("rowVersion").GetString(), title = "Meeting room rules" });
        var block = (await SendAsync(HttpMethod.Post, $"/api/v1/pages/{pageId}/blocks", new { kind = "Text", html = "<p>Leave it tidy.</p>" })).GetProperty("block").GetProperty("id").GetGuid();
        await app.Factory.RunJobsAsync();
        app.Receiver.At(path).Should().HaveCount(2, "blocks are announced once editing has paused, not at every change");
        app.Clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await app.Factory.RunJobsAsync();
        var current = await SendAsync(HttpMethod.Get, $"/api/v1/pages/{pageId}", null);
        await SendAsync(HttpMethod.Patch, $"/api/v1/pages/{pageId}", new { rowVersion = current.GetProperty("rowVersion").GetString(), status = "Published" });
        await SendAsync(HttpMethod.Post, $"/api/v1/pages/{pageId}/comments", new { body = "Who **cleans** on Fridays?", stepId = block });
        await SendAsync(HttpMethod.Delete, $"/api/v1/pages/{pageId}", null);
        await app.Factory.RunJobsAsync();

        var messages = app.Receiver.At(path);
        messages.Should().OnlyContain(m => m.IsSignedWith(secret));
        messages.Select(m => m.Json.GetProperty("data").TryGetProperty("guide", out var guide)).Should().AllBeEquivalentTo(false);
        var updates = messages.Where(m => m.Header("x-nabu-event") == "page.updated").Select(m => m.Json.GetProperty("data")).ToList();
        updates.Select(u => string.Join(',', u.GetProperty("changes").EnumerateArray().Select(c => c.GetString()))).Should().BeEquivalentTo(["title", "blocks", "status"]);
        updates.Should().Contain(u => u.GetProperty("page").GetProperty("title").GetString() == "Meeting room rules");
        messages.Should().ContainSingle(m => m.Header("x-nabu-event") == "page.published")
            .Which.Json.GetProperty("data").GetProperty("page").GetProperty("status").GetString().Should().Be("Published");
        var comment = messages.Should().ContainSingle(m => m.Header("x-nabu-event") == "comment.added").Which.Json.GetProperty("data");
        comment.GetProperty("page").GetProperty("id").GetGuid().Should().Be(pageId);
        comment.GetProperty("comment").GetProperty("text").GetString().Should().Be("Who cleans on Fridays?");
        comment.GetProperty("comment").GetProperty("blockId").GetGuid().Should().Be(block);
        comment.GetProperty("comment").TryGetProperty("stepId", out _).Should().BeFalse();
        comment.GetProperty("comment").GetProperty("url").GetString().Should().StartWith($"https://nabu.test/pages/{pageId}#comment-");
        messages.Should().ContainSingle(m => m.Header("x-nabu-event") == "page.deleted")
            .Which.Json.GetProperty("data").GetProperty("page").GetProperty("inTrash").GetBoolean().Should().BeTrue();
        messages.Should().HaveCount(7);

        await DeleteWebhookAsync(webhookId);
    }

    [Fact]
    public async Task Changes_to_steps_are_sent_once_editing_has_paused()
    {
        const string path = "/steps/ok";
        var (webhookId, _) = await AddWebhookAsync("Steps", path, WebhookEvents.GuideUpdated);
        var guideId = (await CreateGuideAsync("Filing a claim")).GetProperty("id").GetGuid();
        await SendAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/steps", new { instructionHtml = "<p>Open the claims page</p>" });
        await SendAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/steps", new { instructionHtml = "<p>Attach the receipt</p>" });
        await app.Factory.RunJobsAsync();
        app.Receiver.At(path).Should().BeEmpty("steps are announced once editing has paused, not at every change");

        app.Clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await app.Factory.RunJobsAsync();
        var message = app.Receiver.At(path).Should().ContainSingle().Which;
        var data = message.Json.GetProperty("data");
        data.GetProperty("changes").EnumerateArray().Select(c => c.GetString()).Should().Equal("steps");
        data.GetProperty("guide").GetProperty("id").GetGuid().Should().Be(guideId);

        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await app.Factory.RunJobsAsync();
        app.Receiver.At(path).Should().ContainSingle("nothing changed since");
        await DeleteWebhookAsync(webhookId);
    }

    [Fact]
    public async Task A_receiver_that_fails_is_tried_again_for_a_day_then_given_up_on()
    {
        const string path = "/retry/down";
        app.Receiver.StatusOf[path] = 503;
        var (webhookId, secret) = await AddWebhookAsync("Flaky", path, WebhookEvents.GuideCreated);
        var made = app.Clock.GetUtcNow();
        await CreateGuideAsync("Retried guide");
        await app.Factory.RunJobsAsync();

        var waiting = (await DeliveriesAsync(webhookId)).Should().ContainSingle().Which;
        waiting.GetProperty("status").GetString().Should().Be("Pending");
        waiting.GetProperty("attempts").GetInt32().Should().Be(1);
        waiting.GetProperty("responseStatus").GetInt32().Should().Be(503);
        waiting.GetProperty("error").GetString().Should().Be("status");
        waiting.GetProperty("nextAttemptUtc").GetDateTime().Should().Be(made.UtcDateTime.AddMinutes(1));

        foreach (var after in new[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromHours(24) })
        {
            app.Clock.SetUtcNow(made + after);
            await app.Factory.RunJobsAsync();
        }

        var gaveUp = (await DeliveriesAsync(webhookId)).Single();
        gaveUp.GetProperty("status").GetString().Should().Be("Failed");
        gaveUp.GetProperty("attempts").GetInt32().Should().Be(8);
        gaveUp.GetProperty("nextAttemptUtc").ValueKind.Should().Be(JsonValueKind.Null);
        var tries = app.Receiver.At(path);
        tries.Should().HaveCount(8);
        tries.Select(t => t.Header("webhook-id")).Distinct().Should().ContainSingle("every try is the same message");
        tries.Select(t => t.Header("webhook-timestamp")).Should().OnlyHaveUniqueItems("each try is signed when it is sent");
        tries.Should().OnlyContain(t => t.IsSignedWith(secret));

        // Sent again by hand once the receiver is back.
        app.Receiver.StatusOf[path] = 200;
        var deliveryId = gaveUp.GetProperty("id").GetGuid();
        var again = await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Post, $"/api/v1/workspace/webhooks/{webhookId}/deliveries/{deliveryId}/redeliver");
        again.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
        var delivered = (await DeliveriesAsync(webhookId)).Single();
        delivered.GetProperty("status").GetString().Should().Be("Succeeded");
        delivered.GetProperty("attempts").GetInt32().Should().Be(9);
        app.Receiver.At(path).Should().HaveCount(9);
        (await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Post, $"/api/v1/workspace/webhooks/{webhookId}/deliveries/{deliveryId}/redeliver"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "only a failed delivery is sent again");
        await DeleteWebhookAsync(webhookId);
    }

    [Fact]
    public async Task Webhooks_reach_public_addresses_only_unless_the_operator_allows_the_host()
    {
        var port = app.Receiver.Port;
        foreach (var url in new[]
        {
            "http://169.254.169.254/latest/meta-data/",
            $"http://localhost:{port}/ssrf",
            $"http://api.localhost:{port}/ssrf",
            $"http://127.0.0.2:{port}/ssrf",
            $"http://[::1]:{port}/ssrf",
            "http://10.0.0.1/ssrf",
            "http://0.0.0.0/ssrf",
            "http://[::ffff:169.254.169.254]/ssrf",
            "https://intranet.example/ssrf",
        })
        {
            var refused = await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Post, "/api/v1/workspace/webhooks", new { name = "Inside", url, events = new[] { "guide.created" } });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, url);
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("url")[0].GetString().Should().Contain("public addresses", url);
        }

        foreach (var url in new[] { "https://user:secret@hooks.example/in", "ftp://hooks.example/in", "hooks.example/in", "https://" })
        {
            var refused = await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Post, "/api/v1/workspace/webhooks", new { name = "Odd", url, events = new[] { "guide.created" } });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, url);
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("url", out _).Should().BeTrue(url);
        }

        (await app.Factory.QueryAsync(db => db.Webhooks.CountAsync(w => w.Name == "Inside" || w.Name == "Odd", Ct))).Should().Be(0);

        // A name with one public address among private ones is taken (only the public one is ever connected to), and
        // so is a name that cannot be looked up yet: both are checked again on every connection.
        foreach (var url in new[] { "https://mixed.example/in", "https://not-yet.example/in" })
        {
            var taken = await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Post, "/api/v1/workspace/webhooks", new { name = "Named", url, events = new[] { "guide.created" } });
            taken.StatusCode.Should().Be(HttpStatusCode.Created, url);
            var id = (await taken.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("webhook").GetProperty("id").GetGuid();
            (await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Delete, $"/api/v1/workspace/webhooks/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // A name is checked on the address it leads to when the connection is opened, so pointing it somewhere private
        // later (DNS rebinding) gains nothing. Here the webhook's address is changed to localhost behind the API's back.
        const string path = "/ssrf/ok";
        var (rebound, _) = await AddWebhookAsync("Rebound", path, WebhookEvents.GuideCreated);
        await GuideData.ExecuteAsync(app.Factory, db => db.Webhooks.Where(w => w.Id == rebound).ExecuteUpdateAsync(set => set.SetProperty(w => w.Url, $"http://localhost:{port}{path}"), Ct));

        // Redirects are not followed: the receiver's /redirect answers 302 to its /ok.
        var (redirecting, _) = await AddWebhookAsync("Redirecting", "/redirect", WebhookEvents.GuideCreated);

        await CreateGuideAsync("Inside job");
        await app.Factory.RunJobsAsync();
        var blocked = (await DeliveriesAsync(rebound)).Single();
        blocked.GetProperty("error").GetString().Should().Be("not-public");
        blocked.GetProperty("responseStatus").ValueKind.Should().Be(JsonValueKind.Null);
        app.Receiver.At(path).Should().BeEmpty("no connection was opened");
        var redirected = (await DeliveriesAsync(redirecting)).Single();
        redirected.GetProperty("error").GetString().Should().Be("redirect");
        redirected.GetProperty("responseStatus").GetInt32().Should().Be(302);
        app.Receiver.At("/redirect").Should().ContainSingle();
        app.Receiver.At("/ok").Should().BeEmpty("the redirect was not followed");
        app.Factory.Logs.AllText.Should().NotContain("/ssrf/ok", "only a webhook's host is logged");

        await DeleteWebhookAsync(rebound);
        await DeleteWebhookAsync(redirecting);
    }

    [Fact]
    public async Task A_test_message_goes_at_once_and_each_person_may_send_ten_in_ten_minutes()
    {
        const string path = "/ping/ok";
        var token = app.AdminToken;
        var (webhookId, secret) = await AddWebhookAsync("Tested", path, WebhookEvents.GuideDeleted);

        var ping = await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/webhooks/{webhookId}/ping");
        ping.StatusCode.Should().Be(HttpStatusCode.Accepted, await ping.Content.ReadAsStringAsync(Ct));
        var deliveryId = (await ping.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("deliveryId").GetGuid();
        await app.Factory.RunJobsAsync();
        var message = app.Receiver.At(path).Should().ContainSingle().Which;
        message.Header("webhook-id").Should().Be(deliveryId.ToString());
        message.IsSignedWith(secret).Should().BeTrue();
        var data = message.Json;
        data.GetProperty("type").GetString().Should().Be("ping");
        data.GetProperty("data").GetProperty("webhook").GetProperty("id").GetGuid().Should().Be(webhookId);
        data.GetProperty("data").GetProperty("actor").GetProperty("id").GetGuid().Should().Be(app.AdminId);

        // A test that fails is not tried again.
        app.Receiver.StatusOf[path] = 500;
        var second = await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/webhooks/{webhookId}/ping");
        second.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var secondId = (await second.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("deliveryId").GetGuid();
        await app.Factory.RunJobsAsync();
        var failed = (await DeliveriesAsync(webhookId)).Single(d => d.GetProperty("id").GetGuid() == secondId);
        failed.GetProperty("status").GetString().Should().Be("Failed");
        failed.GetProperty("attempts").GetInt32().Should().Be(1);

        // Ten tests in ten minutes per person, on the API and the page alike.
        for (var i = 2; i < 10; i++)
        {
            (await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/webhooks/{webhookId}/ping")).StatusCode.Should().Be(HttpStatusCode.Accepted, $"test {i + 1}");
        }

        var limited = await app.Factory.ApiAsync(token, HttpMethod.Post, $"/api/v1/workspace/webhooks/{webhookId}/ping");
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull();
        await app.Admin.OpenAsync($"/w/hooks/webhooks/{webhookId}");
        (await app.Admin.SubmitAsync("form[action*='handler=Ping']")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        await app.Admin.OpenAsync($"/w/hooks/webhooks/{webhookId}");
        var saved = await app.Admin.SubmitAsync("#edit-webhook", new Dictionary<string, string?> { ["Input.Name"] = "Tested twice" });
        TestBrowser.Location(saved).Should().Be($"/w/hooks/webhooks/{webhookId}", "the page's other forms are not limited");
        await DeleteWebhookAsync(webhookId);
    }

    [Fact]
    public async Task A_new_key_signs_beside_the_old_one_for_a_day()
    {
        const string path = "/rotate/ok";
        var (webhookId, oldSecret) = await AddWebhookAsync("Rotating", path, WebhookEvents.GuideDeleted);

        await app.Owner.OpenAsync($"/w/hooks/webhooks/{webhookId}");
        var rotated = await app.Owner.SubmitAsync("form[action*='handler=Secret']");
        rotated.Headers.CacheControl!.NoStore.Should().BeTrue();
        var newSecret = await ApiTokenData.SecretInAsync(rotated);
        newSecret.Should().StartWith("whsec_").And.NotBe(oldSecret);
        (await app.Factory.AuditAsync(webhookId)).Should().Contain(e => e.Action == "webhook.secret_rotated" && e.ActorUserId == app.OwnerId);

        await PingAsync(webhookId);
        var both = app.Receiver.At(path).Single();
        both.Header("webhook-signature").Split(' ').Should().HaveCount(2);
        both.IsSignedWith(newSecret).Should().BeTrue();
        both.IsSignedWith(oldSecret).Should().BeTrue("receivers still on the old key keep working for a day");
        both.Header("x-nabu-signature").Split(',').Should().HaveCount(3, "a timestamp and a v1 for each key");
        both.IsNabuSignedWith(newSecret).Should().BeTrue();
        both.IsNabuSignedWith(oldSecret).Should().BeTrue();

        app.Clock.Advance(TimeSpan.FromHours(25));
        await PingAsync(webhookId);
        var after = app.Receiver.At(path)[^1];
        after.Header("webhook-signature").Split(' ').Should().ContainSingle();
        after.IsSignedWith(newSecret).Should().BeTrue();
        after.IsSignedWith(oldSecret).Should().BeFalse();
        after.IsNabuSignedWith(newSecret).Should().BeTrue();
        after.IsNabuSignedWith(oldSecret).Should().BeFalse();

        var api = await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Post, $"/api/v1/workspace/webhooks/{webhookId}/secret");
        var answer = await api.Content.ReadFromJsonAsync<JsonElement>(Ct);
        answer.GetProperty("secret").GetString().Should().StartWith("whsec_").And.NotBe(newSecret);
        answer.GetProperty("previousSecretExpiresUtc").GetDateTime().Should().Be(app.Clock.GetUtcNow().UtcDateTime.AddHours(24));
        await DeleteWebhookAsync(webhookId);
    }

    [Fact]
    public async Task A_webhook_turned_off_sends_nothing_and_drops_its_retries()
    {
        app.Receiver.StatusOf["/off/down"] = 500;
        var (webhookId, _) = await AddWebhookAsync("Paused", "/off/down", WebhookEvents.GuideCreated);
        await CreateGuideAsync("Before the pause");
        await app.Factory.RunJobsAsync();
        (await DeliveriesAsync(webhookId)).Single().GetProperty("status").GetString().Should().Be("Pending");

        var off = await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Patch, $"/api/v1/workspace/webhooks/{webhookId}", new { enabled = false });
        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync(Ct));
        (await off.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("enabled").GetBoolean().Should().BeFalse();
        (await app.Factory.AuditAsync(webhookId)).Should().Contain(e => e.Action == "webhook.changed" && e.Details["enabled"] == "false");

        app.Clock.Advance(TimeSpan.FromMinutes(2));
        await CreateGuideAsync("During the pause");
        await app.Factory.RunJobsAsync();
        var dropped = (await DeliveriesAsync(webhookId)).Should().ContainSingle("nothing new is sent while it is off").Which;
        dropped.GetProperty("status").GetString().Should().Be("Failed");
        dropped.GetProperty("error").GetString().Should().Be("turned-off");
        app.Receiver.At("/off/down").Should().ContainSingle();

        var on = await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Patch, $"/api/v1/workspace/webhooks/{webhookId}", new { enabled = true, url = app.Receiver.Url("/off/up") });
        on.StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.Factory.AuditAsync(webhookId)).Should().Contain(e => e.Action == "webhook.changed" && e.Details["enabled"] == "true" && e.Details["host"] == "127.0.0.1");
        await CreateGuideAsync("After the pause");
        await app.Factory.RunJobsAsync();
        app.Receiver.At("/off/up").Should().ContainSingle().Which.Json.GetProperty("data").GetProperty("guide").GetProperty("title").GetString().Should().Be("After the pause");
        await DeleteWebhookAsync(webhookId);
    }

    [Fact]
    public async Task Only_owners_and_admins_reach_webhooks_and_another_workspaces_answer_404()
    {
        Guid gils;
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var (created, error) = await scope.ServiceProvider.GetRequiredService<WebhookService>().CreateAsync(
                app.GlobexId, app.GilId, new WebhookInput("Globex feed", app.Receiver.Url("/globex/ok"), ["guide.created"]), Ct);
            error.Should().BeNull();
            gils = created!.WebhookId;
        }

        foreach (var (method, url, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, $"/api/v1/workspace/webhooks/{gils}", null),
            (HttpMethod.Patch, $"/api/v1/workspace/webhooks/{gils}", new { name = "Taken over" }),
            (HttpMethod.Post, $"/api/v1/workspace/webhooks/{gils}/secret", null),
            (HttpMethod.Post, $"/api/v1/workspace/webhooks/{gils}/ping", null),
            (HttpMethod.Get, $"/api/v1/workspace/webhooks/{gils}/deliveries", null),
            (HttpMethod.Delete, $"/api/v1/workspace/webhooks/{gils}", null),
        })
        {
            (await app.Factory.ApiAsync(app.OwnerToken, method, url, body)).StatusCode.Should().Be(HttpStatusCode.NotFound, $"{method} {url}");
        }

        (await app.Owner.GetAsync($"/w/hooks/webhooks/{gils}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var listed = await (await app.Factory.ApiGetAsync(app.OwnerToken, "/api/v1/workspace/webhooks")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        listed.EnumerateArray().Should().NotContain(w => w.GetProperty("id").GetGuid() == gils);
        var row = await app.Factory.QueryAsync(db => db.Webhooks.AsNoTracking().SingleAsync(w => w.Id == gils, Ct));
        row.Name.Should().Be("Globex feed");
        (await app.Factory.QueryAsync(db => db.WebhookDeliveries.CountAsync(d => d.WebhookId == gils, Ct))).Should().Be(0);

        var editorToken = app.EditorToken;
        (await app.Factory.ApiGetAsync(editorToken, "/api/v1/workspace/webhooks")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "webhooks are for owners and admins");
        var guidesOnly = app.GuidesOnlyToken;
        (await app.Factory.ApiGetAsync(guidesOnly, "/api/v1/workspace/webhooks")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "tokens need the admin scope");
    }

    [Fact]
    public async Task Logs_are_kept_thirty_days_and_messages_naming_an_erased_person_go()
    {
        const string path = "/log/ok";
        var (webhookId, _) = await AddWebhookAsync("Logged", path, WebhookEvents.GuideCreated);
        using var erin = await app.Owner.AddMemberAsync(app.Factory, "erin@hooks.example", WorkspaceRole.Editor, "Erin Eraseme");
        var erinId = await app.Factory.UserIdAsync("erin@hooks.example");
        (await erin.SendJsonAsync(HttpMethod.Post, "/api/v1/guides", new { title = "Erin's guide" })).StatusCode.Should().Be(HttpStatusCode.Created);
        await CreateGuideAsync("Olive's guide");
        await app.Factory.RunJobsAsync();
        (await DeliveriesAsync(webhookId)).Should().HaveCount(2);

        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            // As the product asks: deactivated first, her guide going to Olive, then erased.
            (await scope.ServiceProvider.GetRequiredService<MemberDeactivationService>().DeactivateAsync(app.WorkspaceId, app.OwnerId, erinId, app.OwnerId, Ct)).Succeeded.Should().BeTrue();
            var erased = await scope.ServiceProvider.GetRequiredService<PersonalDataService>().EraseAsync(erinId, app.OwnerId, Nabu.Core.Events.UserErased.ByWorkspaceOwner, app.WorkspaceId, Ct);
            erased.Succeeded.Should().BeTrue(erased.Error);
        }

        var left = await DeliveriesAsync(webhookId);
        left.Should().ContainSingle("the message that named Erin is gone with her data")
            .Which.GetProperty("payload").GetProperty("data").GetProperty("actor").GetProperty("id").GetGuid().Should().Be(app.OwnerId);

        // Finished deliveries older than Webhooks:DeliveryRetentionDays (30) are deleted.
        await GuideData.ExecuteAsync(app.Factory, db => db.WebhookDeliveries.Where(d => d.WebhookId == webhookId)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.CreatedUtc, app.Clock.GetUtcNow().UtcDateTime.AddDays(-31)), Ct));
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetServices<IMaintenanceTask>().OfType<WebhookCleanupTask>().Single().RunAsync(Ct);
        }

        (await DeliveriesAsync(webhookId)).Should().BeEmpty();
        await DeleteWebhookAsync(webhookId);
    }

    private async Task<(Guid Id, string Secret)> AddWebhookAsync(string name, string path, params string[] events)
    {
        var response = await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Post, "/api/v1/workspace/webhooks", new { name, url = app.Receiver.Url(path), events });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = json.GetProperty("webhook").GetProperty("id").GetGuid();
        response.Headers.Location!.OriginalString.Should().Be($"/api/v1/workspace/webhooks/{id}");
        return (id, json.GetProperty("secret").GetString()!);
    }

    private async Task DeleteWebhookAsync(Guid id) =>
        (await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Delete, $"/api/v1/workspace/webhooks/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

    private async Task PingAsync(Guid id)
    {
        (await app.Factory.ApiAsync(app.OwnerToken, HttpMethod.Post, $"/api/v1/workspace/webhooks/{id}/ping")).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
    }

    private Task<JsonElement> CreateGuideAsync(string title) => SendAsync(HttpMethod.Post, "/api/v1/guides", new { title });

    private async Task<JsonElement> SendAsync(HttpMethod method, string url, object? body)
    {
        var response = await app.Factory.ApiAsync(app.OwnerToken, method, url, body);
        response.IsSuccessStatusCode.Should().BeTrue($"{method} {url}: {await response.Content.ReadAsStringAsync(Ct)}");
        return response.StatusCode == HttpStatusCode.NoContent ? default : await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task<List<JsonElement>> DeliveriesAsync(Guid webhookId)
    {
        var response = await app.Factory.ApiGetAsync(app.OwnerToken, $"/api/v1/workspace/webhooks/{webhookId}/deliveries");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray()];
    }
}

/// <summary>
/// EXT-03 (ADR 0065): names for the save-time SSRF check. <c>intranet.example</c> has only private addresses,
/// <c>mixed.example</c> a private and a public one; every other name cannot be looked up.
/// </summary>
internal sealed class FakeHostLookup : Nabu.Infrastructure.Security.IHostLookup
{
    public Task<IPAddress[]?> FindAsync(string host, CancellationToken cancellationToken) => Task.FromResult<IPAddress[]?>(host switch
    {
        "intranet.example" => [IPAddress.Parse("10.20.30.40"), IPAddress.Parse("fd00::1")],
        "mixed.example" => [IPAddress.Parse("10.20.30.41"), IPAddress.Parse("93.184.215.14")],
        _ => null,
    });
}
