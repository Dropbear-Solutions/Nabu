using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.HoneyTraps;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Pages;
using Nabu.Web.Accounts;
using Nabu.Web.Endpoints;

namespace Nabu.IntegrationTests.Localization;

/// <summary>
/// L10N-01 (ADR 0029): with the pseudo-language on, every page shows only text from the resources. Each page is
/// loaded and every visible text and label (titles, aria-labels, placeholders, alt text, validation messages,
/// confirmation questions) is checked; whatever is not wrapped in ⟦ ⟧ must be data (a guide's title, a person's name)
/// or a value formatted by the culture (the names of months and days).
/// </summary>
public sealed partial class PseudoLocaleTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Owner = "olive@example.com";
    private const string Workspace = "Acme Expenses";
    private const string OtherWorkspace = "Globex Travel";
    private const string GuideTitle = "How to file an expense";
    private const string TrashedTitle = "Old expense policy";
    private const string ProviderName = "Acme SSO";
    private const string Dana = "dana@example.com";
    private const string Rui = "rui@example.com";
    private const string TokenName = "Nightly export";
    private const string KeyName = "Docs sync";
    private const string PatternRule = "Employee numbers";
    private const string RulePattern = @"EMP-\d{5}";
    private const string SelectorRule = "Account numbers";
    private const string RuleSelector = "#account-number";
    private const string PageTitle = "Expense handbook";
    private const string WebhookName = "Help desk";
    private const string Tess = "tess@example.com";
    private const string Bait = "/.env";
    private const string BlockedAddress = "203.0.113.5";
    private const string ReportedAddress = "203.0.113.6";

    private static readonly HtmlParser Parser = new();

    private NabuAppFactory _factory = null!;
    private SeededGuide _guide = null!;
    private Nabu.Core.Permissions.Folder _folder = null!;
    private string _shareUrl = null!;
    private string _protectedShareUrl = null!;
    private Guid _pageId;
    private Guid _webhookId;
    private string _invitationUrl = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true }.WithPseudoLocale();
        _factory.Settings["Authentication:LocalAccounts:AllowSelfRegistration"] = "true";

        // SEC-04: another sign-in provider, so its buttons and the profile's link section are checked (never contacted).
        _factory.Settings["Authentication:OpenIdConnect:Providers:sso:DisplayName"] = ProviderName;
        _factory.Settings["Authentication:OpenIdConnect:Providers:sso:Authority"] = "https://sso.example.test/realms/acme";
        _factory.Settings["Authentication:OpenIdConnect:Providers:sso:ClientId"] = "nabu";

        // SEC-20 (ADR 0091): honey traps on, with something in every table of their page. Acme is the server's workspace,
        // so its audit page shows its note about strangers too.
        _factory.WithHoneyTraps();
        _factory.Settings["HoneyTraps:Alerts:To"] = Owner;
        _factory.Settings["HoneyTraps:DecoyAddresses:Block"] = "Both";
        _factory.Settings["Audit:ServerWorkspace"] = "acme-expenses";
        var ownerId = await _factory.CreateOwnerOfNewWorkspaceAsync(Owner, Workspace);
        _guide = await _factory.CreateGuideAsync(Owner, GuideTitle);

        // LIB-03: a folder with a folder in it, so the tree, the folder page and its commands are checked.
        var workspaceId = await _factory.WorkspaceIdAsync(Workspace);
        _folder = await _factory.CreateFolderAsync(workspaceId, ownerId, "Expenses");
        await _factory.CreateFolderAsync(workspaceId, ownerId, "Expenses", _folder, restricted: true);

        // LIB-08: something in the trash, so the trash page shows its table.
        await _factory.TrashGuideAsync((await _factory.CreateGuideAsync(Owner, TrashedTitle)).Id, ownerId);

        // GEN-06: a section heading, so its markup on the viewer, the editor and the shared page is checked too. Its
        // title is data: a page title from the recording ("Expenses", listed in Data).
        await _factory.AddSectionAsync(_guide.Id, "Expenses", 0);

        using var owner = new TestBrowser(_factory);
        (await owner.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var link = await owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guide.Id}/link", new { access = "Anyone" });
        link.IsSuccessStatusCode.Should().BeTrue(await link.Content.ReadAsStringAsync(Ct));
        _shareUrl = new Uri((await link.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("url").GetString()!).PathAndQuery;

        // SHR-04 (ADR 0060): a link with a password, so its password page is checked.
        var protectedGuide = await _factory.CreateGuideAsync(Owner, GuideTitle);
        var protectedLink = await owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{protectedGuide.Id}/link", new { access = "Anyone", password = "correct horse battery" });
        protectedLink.IsSuccessStatusCode.Should().BeTrue(await protectedLink.Content.ReadAsStringAsync(Ct));
        _protectedShareUrl = new Uri((await protectedLink.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("url").GetString()!).PathAndQuery;
        (await owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{_guide.Id}/tags", new { tags = new[] { "Expenses" } })).IsSuccessStatusCode.Should().BeTrue();

        // PAG-01 and PAG-02 (ADR 0059): a page in the folder with a block of every kind readers see, so the page, its
        // editor and the library's list of pages are checked. Its title, heading, text and file name are data.
        _pageId = (await owner.CreatePageAsync(PageTitle, _folder.Id)).Id();
        await owner.AddBlockAsync(_pageId, "Heading", new { text = "Expenses" });
        await owner.AddBlockAsync(_pageId, "Text", new { html = "<p>Wait for the receipt to upload.</p>" });
        await owner.AddBlockAsync(_pageId, "Guide", new { guideId = _guide.Id });
        await owner.AddBlockAsync(_pageId, "Video", new { videoUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ" });
        await owner.UploadedAsync(_pageId, await owner.AddBlockAsync(_pageId, "Video"), PageApi.Mp4, "Expenses.mp4", "video/mp4");
        await owner.UploadedAsync(_pageId, await owner.AddBlockAsync(_pageId, "Image", new { text = "Expenses" }), GuideData.Screenshot(), "Expenses.png", "image/png");
        await owner.UploadedAsync(_pageId, await owner.AddBlockAsync(_pageId, "File"), "Expenses"u8.ToArray(), "Expenses", "text/plain");

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<WorkspaceService>().InviteAsync(workspaceId, ownerId, "nia@example.com", WorkspaceRole.Editor, Ct)).Succeeded.Should().BeTrue();

            // USR-11: Olive is in a second workspace too, so the navbar has the workspace switcher.
            await _factory.CreateOwnerOfNewWorkspaceAsync("mallory@globex.example", OtherWorkspace);
            await scope.ServiceProvider.GetRequiredService<WorkspaceService>().AddMemberAsync(await _factory.WorkspaceIdAsync(OtherWorkspace), ownerId, WorkspaceRole.Editor, Ct);
        }

        // USR-08: a member who can be deactivated (the dialog) and one who was (the list of deactivated members).
        await _factory.AddMemberAsync(workspaceId, Dana, WorkspaceRole.Editor);
        var ruiId = await _factory.AddMemberAsync(workspaceId, Rui, WorkspaceRole.Viewer);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<MemberDeactivationService>().DeactivateAsync(workspaceId, ownerId, ruiId, ownerId, Ct)).Succeeded.Should().BeTrue();
        }

        // COL-06: a notification, so the bell and the notifications page show one.
        var danaId = await _factory.UserIdAsync(Dana);
        await GuideData.ExecuteAsync(_factory, db =>
        {
            db.Notifications.Add(new Nabu.Core.Notifications.Notification
            {
                UserId = ownerId,
                WorkspaceId = workspaceId,
                Type = Nabu.Core.Notifications.NotificationTypes.OwnershipTransferred,
                ItemType = Nabu.Core.Permissions.ItemType.Guide,
                ItemId = _guide.Id,
                ActorUserId = danaId,
                SourceEventId = Guid.NewGuid(),
                CreatedUtc = DateTime.UtcNow,
            });
            return Task.CompletedTask;
        });

        // SEC-08: a personal access token and an API key, so their lists are checked. A token's prefix is random; these
        // are set to one the test knows (data, like a guide's title).
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var tokens = scope.ServiceProvider.GetRequiredService<ApiTokenService>();
            (await tokens.CreatePersonalAsync(ownerId, TokenName, [ApiScopes.GuidesRead, ApiScopes.Sharing], 30, workspaceId, Ct)).Succeeded.Should().BeTrue();
            (await tokens.CreateKeyAsync(workspaceId, ownerId, KeyName, WorkspaceRole.Editor, [ApiScopes.GuidesRead], null, Ct)).Outcome.Should().Be(ApiKeyOutcome.Done);
            var db = scope.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Data.NabuDbContext>();
            await db.ApiTokens.Where(t => t.Kind == ApiTokenKind.Personal).ExecuteUpdateAsync(set => set.SetProperty(t => t.Prefix, ApiTokenSecret.PersonalPrefix + "0000"), Ct);
            await db.ApiTokens.Where(t => t.Kind == ApiTokenKind.WorkspaceKey).ExecuteUpdateAsync(set => set.SetProperty(t => t.Prefix, ApiTokenSecret.KeyPrefix + "1111"), Ct);
        }

        // PRV-05: a rule of two kinds, one of them off, so the redaction page's list is checked.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var redaction = scope.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Privacy.RedactionSettingsService>();
            (await redaction.CreateRuleAsync(workspaceId, ownerId, WorkspaceRole.Owner, "Pattern", PatternRule, RulePattern, enabled: true, Ct)).Succeeded.Should().BeTrue();
            (await redaction.CreateRuleAsync(workspaceId, ownerId, WorkspaceRole.Owner, "CssSelector", SelectorRule, RuleSelector, enabled: false, Ct)).Succeeded.Should().BeTrue();
        }

        // EXT-03 (ADR 0065): a webhook with a delivery that failed, so its pages and its log are checked.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var (created, error) = await scope.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Webhooks.WebhookService>().CreateAsync(
                workspaceId, ownerId, new Nabu.Infrastructure.Webhooks.WebhookInput(WebhookName, "https://hooks.example.com/nabu", ["guide.created"]), Ct);
            error.Should().BeNull();
            _webhookId = created!.WebhookId;
            var db = scope.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Data.NabuDbContext>();
            db.WebhookDeliveries.Add(new Nabu.Core.Webhooks.WebhookDelivery
            {
                WebhookId = _webhookId,
                WorkspaceId = workspaceId,
                Event = "guide.created",
                Payload = "{\"type\":\"guide.created\"}",
                Status = Nabu.Core.Webhooks.WebhookDeliveryStatus.Failed,
                Attempts = 8,
                CreatedUtc = DateTime.UtcNow,
                LastAttemptUtc = DateTime.UtcNow,
                ResponseStatus = 500,
                Error = "status",
                DurationMs = 42,
            });
            await db.SaveChangesAsync(Ct);
        }

        // SEC-20: someone signed in was caught, a stranger too, and one who only followed a link.
        await _factory.AddMemberAsync(workspaceId, Tess, WorkspaceRole.Viewer);
        using (var tess = _factory.From(BlockedAddress))
        using (var stranger = _factory.From(ReportedAddress))
        {
            await tess.SignInAsync(Tess);
            await tess.GetAsync(Bait);
            await stranger.LedToAsync(Bait, "cross-site", "document");
        }

        await _factory.RunJobsAsync();
        _invitationUrl = new Uri(InvitationLink().Match(_factory.Outbox.To("nia@example.com").TextBody).Value).PathAndQuery;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Every_page_a_signed_in_person_sees_is_translatable()
    {
        using var browser = new TestBrowser(_factory).InPseudoLocale();
        (await browser.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // USR-11 (ADR 0034): the library and admin pages at their addresses in the workspace ("/" redirects there).
        await CheckAsync(
            browser,
            "/",
            "/w/acme-expenses?q=zzzz",
            "/w/acme-expenses?status=all&from=2026-01-01&to=2030-12-31&sort=name",
            "/w/acme-expenses?view=favourites",
            $"/w/acme-expenses?folder={_folder.Id}",
            $"/guides/{_guide.Id}",
            $"/guides/{_guide.Id}?mode=steps",
            $"/guides/{_guide.Id}?mode=text",
            $"/guides/{_guide.Id}/edit",
            $"/guides/{_guide.Id}/analytics",
            $"/guides/{_guide.Id}/redactions",
            $"/guides/{_guide.Id}/analytics?days=7",
            $"/pages/{_pageId}",
            $"/pages/{_pageId}/edit",
            "/Account/Profile",
            "/Account/ChangePassword",
            "/Account/TwoFactor",
            "/Account/Sessions",
            "/Account/Tokens",
            "/Account/Notifications",
            "/w/acme-expenses/members",
            "/w/acme-expenses/settings",
            "/w/acme-expenses/tags",
            "/w/acme-expenses/teams",
            "/w/acme-expenses/apikeys",
            "/w/acme-expenses/webhooks",
            $"/w/acme-expenses/webhooks/{_webhookId}",
            "/w/acme-expenses/dashboard",
            "/w/acme-expenses/analytics",
            "/w/acme-expenses?sort=mostviewed",
            "/w/acme-expenses/audit",
            "/w/acme-expenses/audit?category=Account&from=2020-01-01&to=2030-12-31",
            "/w/acme-expenses/honeytraps",
            "/w/acme-expenses/redaction",
            "/w/acme-expenses/redaction/review",
            "/w/acme-expenses/trash",
            "/w/globex-travel",
            "/w/no-such-workspace",
            $"/guides/{Guid.NewGuid()}");
    }

    [Fact]
    public async Task Every_page_a_visitor_sees_is_translatable()
    {
        using var browser = new TestBrowser(_factory).InPseudoLocale();

        await CheckAsync(
            browser,
            "/Account/Login",
            "/Account/Register",
            "/Account/ForgotPassword",
            "/Account/ResendConfirmation",
            "/Account/AccessDenied",
            $"/Account/ConfirmEmail?userId={Guid.NewGuid()}&code=x",
            $"/Account/ResetPassword?userId={Guid.NewGuid()}&code=x",
            _shareUrl,
            _shareUrl.Replace("/s/", "/embed/", StringComparison.Ordinal),
            _protectedShareUrl,
            _protectedShareUrl.Replace("/s/", "/embed/", StringComparison.Ordinal),
            _invitationUrl,
            "/developers/api",
            "/Status/404",
            "/Status/500");
    }

    [Fact]
    public async Task The_setup_page_of_a_new_server_is_translatable()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithPseudoLocale();
        using var browser = new TestBrowser(factory).InPseudoLocale();

        await CheckAsync(browser, "/Setup");
    }

    [Fact]
    public async Task Messages_after_a_form_is_sent_are_translatable()
    {
        using var browser = new TestBrowser(_factory).InPseudoLocale();
        var failures = new StringBuilder();

        // A wrong password and an empty registration form.
        await browser.OpenAsync("/Account/Login");
        Inspect("/Account/Login (wrong password)", await HtmlAsync(await browser.SubmitAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = Owner, ["Input.Password"] = "wrong" })), failures);
        await browser.OpenAsync("/Account/Register");
        Inspect("/Account/Register (empty)", await HtmlAsync(await browser.SubmitAsync("main form", new Dictionary<string, string?>())), failures);

        failures.ToString().Should().BeEmpty("every message must come from the resources");
    }

    [Fact]
    public async Task Messages_after_deactivating_and_reactivating_members_are_translatable()
    {
        using var browser = new TestBrowser(_factory).InPseudoLocale();
        (await browser.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var ownerId = await _factory.UserIdAsync(Owner);
        var failures = new StringBuilder();

        // USR-08: deactivating (and a refusal), reactivating, and the sign-in page of a deactivated account.
        await browser.OpenAsync("/Workspace/Members");
        var danaId = await _factory.UserIdAsync(Dana);
        var deactivated = await browser.SubmitAsync("form[action*='handler=Deactivate']", new Dictionary<string, string?> { ["userId"] = danaId.ToString(), ["receiverId"] = ownerId.ToString() });
        Inspect("/Workspace/Members (deactivated)", await HtmlAsync(await browser.GetAsync(TestBrowser.Location(deactivated))), failures);
        await browser.OpenAsync("/Workspace/Members");
        var refused = await browser.PostAsync("/w/acme-expenses/members?handler=Deactivate", new Dictionary<string, string?> { ["userId"] = danaId.ToString(), ["receiverId"] = ownerId.ToString() });
        Inspect("/Workspace/Members (refused)", await HtmlAsync(await browser.GetAsync(TestBrowser.Location(refused))), failures);
        await browser.OpenAsync("/Workspace/Members");
        var reactivated = await browser.SubmitAsync(browser.FormNear("form[action*='handler=Reactivate']", Rui));
        Inspect("/Workspace/Members (reactivated)", await HtmlAsync(await browser.GetAsync(TestBrowser.Location(reactivated))), failures);

        using var visitor = new TestBrowser(_factory).InPseudoLocale();
        Inspect("/Account/Login (deactivated)", await HtmlAsync(await visitor.SignInAsync(Dana)), failures);

        failures.ToString().Should().BeEmpty("every message must come from the resources");
    }

    [Fact]
    public async Task Messages_after_making_and_ending_tokens_keys_and_sessions_are_translatable()
    {
        using var browser = new TestBrowser(_factory).InPseudoLocale();
        (await browser.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        using var other = new TestBrowser(_factory);
        (await other.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var failures = new StringBuilder();

        // SEC-08: a token made (shown once, with its random prefix in the list), refused, and revoked.
        var made = await browser.PostTokenFormAsync("Weekly report", [ApiScopes.GuidesRead]);
        var token = await ApiTokenData.SecretInAsync(made);
        Inspect("/Account/Tokens (made)", await HtmlAsync(made), failures, token[..13], "Weekly report");
        Inspect("/Account/Tokens (refused)", await HtmlAsync(await browser.PostTokenFormAsync(string.Empty, [])), failures, token[..13], "Weekly report");
        var tokenId = (await _factory.TokenRowAsync(token)).Id;
        await browser.OpenAsync("/Account/Tokens");
        var revoked = await browser.SubmitAsync($"form[action*='handler=Revoke'][action*='{tokenId}']");
        Inspect("/Account/Tokens (revoked)", await HtmlAsync(await browser.GetAsync(TestBrowser.Location(revoked))), failures, token[..13], "Weekly report");

        // SEC-08: a key made, revoked and deleted.
        var key = await ApiTokenData.SecretInAsync(await browser.PostKeyFormAsync("acme-expenses", "Importer", WorkspaceRole.Viewer, [ApiScopes.GuidesRead]));
        var keyRow = await _factory.TokenRowAsync(key);
        Inspect("/w/acme-expenses/apikeys (made)", (await browser.OpenAsync("/w/acme-expenses/apikeys")).DocumentElement.OuterHtml, failures, key[..13], "Importer");
        var keyRevoked = await browser.SubmitAsync($"form[action*='handler=Revoke'][action*='{keyRow.Id}']");
        Inspect("/w/acme-expenses/apikeys (revoked)", await HtmlAsync(await browser.GetAsync(TestBrowser.Location(keyRevoked))), failures, key[..13], "Importer");
        await browser.OpenAsync("/w/acme-expenses/apikeys");
        var keyDeleted = await browser.SubmitAsync($"form[action*='handler=Delete'][action*='{keyRow.Id}']");
        Inspect("/w/acme-expenses/apikeys (deleted)", await HtmlAsync(await browser.GetAsync(TestBrowser.Location(keyDeleted))), failures);

        // SEC-12: another browser signed out.
        await browser.OpenAsync("/Account/Sessions");
        var ended = await browser.SubmitAsync("#end-other-sessions");
        Inspect("/Account/Sessions (others signed out)", await HtmlAsync(await browser.GetAsync(TestBrowser.Location(ended))), failures);

        failures.ToString().Should().BeEmpty("every message must come from the resources");
    }

    [Fact]
    public async Task Messages_after_testing_what_is_masked_and_refusing_a_rule_are_translatable()
    {
        using var browser = new TestBrowser(_factory).InPseudoLocale();
        (await browser.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var failures = new StringBuilder();
        const string Sample = "Badge EMP-12345 for dana@example.com";
        var slow = new string('a', 40) + "!";

        // PRV-05: what the tester found (with the rule and the detector that found it), and a pattern that ran out of time.
        await browser.OpenAsync("/w/acme-expenses/redaction");
        var tested = await browser.SubmitAndFollowAsync("#tester-form", new Dictionary<string, string?> { ["Tester.Sample"] = Sample });
        tested.QuerySelectorAll("#tester-highlighted mark").Should().HaveCount(2);
        Inspect("/w/acme-expenses/redaction (tested)", tested.DocumentElement.OuterHtml, failures, Sample, "Badge", "EMP-12345", "for", "dana@example.com");
        await browser.OpenAsync("/w/acme-expenses/redaction");
        var timedOut = await browser.SubmitAndFollowAsync("#tester-form", new Dictionary<string, string?> { ["Tester.Sample"] = slow, ["Tester.Pattern"] = "(a+)+$" });
        timedOut.QuerySelectorAll(".tester-timeout").Should().ContainSingle();
        Inspect("/w/acme-expenses/redaction (ran out of time)", timedOut.DocumentElement.OuterHtml, failures, slow);

        // PRV-05: a rule refused with the reason, and one added.
        await browser.OpenAsync("/w/acme-expenses/redaction");
        var refused = await browser.SubmitAndFollowAsync("#add-rule", new Dictionary<string, string?> { ["NewRule.Kind"] = "Pattern", ["NewRule.Name"] = "Broken", ["NewRule.Value"] = "(EMP" });
        refused.QuerySelector("#new-rule-value-error").Should().NotBeNull();
        Inspect("/w/acme-expenses/redaction (refused)", refused.DocumentElement.OuterHtml, failures);
        await browser.OpenAsync("/w/acme-expenses/redaction");
        var added = await browser.SubmitAsync("#add-rule", new Dictionary<string, string?> { ["NewRule.Kind"] = "WindowName", ["NewRule.Name"] = "Payroll", ["NewRule.Value"] = "Payroll" });
        Inspect("/w/acme-expenses/redaction (added)", await HtmlAsync(await browser.GetAsync(TestBrowser.Location(added))), failures, "Payroll");

        failures.ToString().Should().BeEmpty("every message must come from the resources");
    }

    [Fact]
    public async Task Messages_after_moving_a_guide_to_the_trash_are_translatable()
    {
        using var browser = new TestBrowser(_factory).InPseudoLocale();
        (await browser.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var failures = new StringBuilder();

        // LIB-08: the confirmation, then the message with "Undo" in the library.
        Inspect("viewer", (await browser.OpenAsync($"/guides/{_guide.Id}")).DocumentElement.OuterHtml, failures);
        var moved = await browser.SubmitAsync("form[action*='handler=Trash']");
        Inspect("library after moving to the trash", await HtmlAsync(await browser.GetAsync(TestBrowser.Location(moved))), failures);

        failures.ToString().Should().BeEmpty("every message must come from the resources");
    }

    [Fact]
    public async Task Scripts_receive_their_text_in_the_page_language()
    {
        using var browser = new TestBrowser(_factory).InPseudoLocale();
        var page = await browser.OpenAsync("/Account/Login");
        var source = page.QuerySelectorAll("script[src]").Select(s => s.GetAttribute("src")!).Single(s => s.StartsWith("/i18n/", StringComparison.Ordinal));

        source.Should().StartWithEquivalentOf($"/i18n/{PseudoLocalization.Culture}.js?v=");
        var script = await browser.GetAsync(source);
        script.Headers.CacheControl!.ToString().Should().Contain("immutable");
        var text = await script.Content.ReadAsStringAsync(Ct);
        const string Assignment = "window.nabu.strings=";
        var strings = JsonDocument.Parse(text[(text.IndexOf(Assignment, StringComparison.Ordinal) + Assignment.Length)..text.LastIndexOf(';')]).RootElement;
        strings.EnumerateObject().Should().NotBeEmpty().And.OnlyContain(p => p.Value.GetString()!.StartsWith(PseudoLocalization.Open));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task CheckAsync(TestBrowser browser, params string[] urls)
    {
        var failures = new StringBuilder();
        foreach (var url in urls)
        {
            var response = await browser.GetAsync(url);
            for (var i = 0; i < 5 && TestBrowser.IsRedirect(response.StatusCode); i++)
            {
                response = await browser.GetAsync(TestBrowser.Location(response));
            }

            Inspect(url, await HtmlAsync(response), failures);
        }

        failures.ToString().Should().BeEmpty("every piece of text on a page must come from the resources");
    }

    private static async Task<string> HtmlAsync(HttpResponseMessage response) => await response.Content.ReadAsStringAsync(Ct);

    /// <summary>
    /// Adds every untranslated piece of text on the page to <paramref name="failures"/>. <paramref name="data"/> is text
    /// the test made that the page shows as it is (a token's random prefix, say).
    /// </summary>
    private static void Inspect(string url, string html, StringBuilder failures, params string[] data)
    {
        var document = Parser.ParseDocument(html);
        var texts = new List<string> { document.Title ?? string.Empty };

        // Every element and every element of a <template> (scripts copy those onto the page later).
        // Elements marked translate="no" (HTML's own way to say "data, not language": codes, names, addresses, what
        // people typed) are left out, with everything in them.
        var elements = document.Body!.QuerySelectorAll("*")
            .Concat(document.QuerySelectorAll("template").OfType<AngleSharp.Html.Dom.IHtmlTemplateElement>().SelectMany(t => t.Content.QuerySelectorAll("*")))
            .Where(e => e.Closest("script, style, noscript, [translate=no]") is null)
            .ToList();
        foreach (var element in elements)
        {
            // A sentence with markup (L.Html) spans several text nodes, so whole elements are checked: the outermost
            // element with text of its own, with the text of everything inside it.
            if (HasOwnText(element) && !(element.ParentElement is { } parent && HasOwnText(parent)))
            {
                texts.Add(TranslatableText(element));
            }

            foreach (var attribute in element.Attributes)
            {
                var name = attribute.Name;

                // data-val-{rule} holds a validation message; data-val-{rule}-{parameter} does not (data-val-equalto-other="*.Password").
                var visible = name is "title" or "aria-label" or "placeholder" or "alt" or "data-confirm"
                    || (name.StartsWith("data-val-", StringComparison.Ordinal) && name.IndexOf('-', "data-val-".Length) < 0)
                    || (name == "value" && element.LocalName == "input" && element.GetAttribute("type") is "submit" or "button" or "reset");
                if (visible)
                {
                    texts.Add(attribute.Value);
                }
            }
        }

        foreach (var text in texts)
        {
            var left = PseudoLocalization.Untranslated(text);
            foreach (var known in data.Concat(Data).OrderByDescending(d => d.Length))
            {
                left = left.Replace(known, " ", StringComparison.Ordinal);
            }

            var line = $"{url}: {Regex.Replace(text.Trim(), @"\s+", " ")}";
            if (Words().IsMatch(left) && !failures.ToString().Contains(line + Environment.NewLine, StringComparison.Ordinal))
            {
                failures.AppendLine(line);
            }
        }
    }

    private static bool HasOwnText(IElement element) => element.ChildNodes.OfType<IText>().Any(t => !string.IsNullOrWhiteSpace(t.Text));

    /// <summary>The text of an element and everything in it, but for what is marked <c>translate="no"</c>.</summary>
    private static string TranslatableText(INode node) => node switch
    {
        IText text => text.Text,
        IElement element when element.GetAttribute("translate") == "no" => " ",
        _ => string.Concat(node.ChildNodes.Select(TranslatableText)),
    };

    /// <summary>Text that is data, not interface: what the test stored, and names the culture and time zone lists show.</summary>
    private static IEnumerable<string> Data =>
    [
        GuideTitle, TrashedTitle, PageTitle, Workspace, OtherWorkspace, Owner, "olive", "nia@example.com", "expenses.example.com", Dana, "dana", Rui, "rui", ProviderName,
        "Click New expense", "New expense", "Click", "Wait for the receipt to upload.", "Expenses",

        // SEC-20: who was caught.
        Tess, "tess",

        // SEC-08: the names of tokens and keys, their prefixes and the scopes' names, which are identifiers.
        TokenName, KeyName, ApiTokenSecret.PersonalPrefix, ApiTokenSecret.KeyPrefix, .. ApiScopes.All.Select(s => s.Name),

        // EXT-03: the webhook's name, and the address's placeholder.
        WebhookName, "https://",

        // PRV-05: the redaction rules' names and values, which are also the examples of a pattern and a selector.
        PatternRule, RulePattern, SelectorRule, RuleSelector,

        // Server settings the test host uses, shown on the workspace settings page.
        "nabu@nabu.test", "localhost:2525",
        "Nabu", AppVersion.Current,

        // Dates are formatted by the culture (en-GB here), not translated by Nabu.
        .. System.Globalization.CultureInfo.GetCultureInfo("en-GB").DateTimeFormat.AbbreviatedMonthNames.Where(m => m.Length > 0),
        .. System.Globalization.CultureInfo.GetCultureInfo("en-GB").DateTimeFormat.MonthNames.Where(m => m.Length > 0),
        .. System.Globalization.CultureInfo.GetCultureInfo("en-GB").DateTimeFormat.DayNames,
        .. System.Globalization.CultureInfo.GetCultureInfo("en-GB").DateTimeFormat.AbbreviatedDayNames,
        "am", "pm", "AM", "PM",
        .. Cultures.Supported.Select(c => c.DisplayName),
        .. TimeZones.All.Select(z => z.Name),
    ];

    [GeneratedRegex("[A-Za-z]{2,}")]
    private static partial Regex Words();

    [GeneratedRegex(@"https://nabu\.test/Invitations/Accept\S+")]
    private static partial Regex InvitationLink();
}
