using System.Globalization;
using System.Text;
using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Ai;
using Nabu.Core.Guides;
using Nabu.Core.HoneyTraps;
using Nabu.Core.Imaging;
using Nabu.Core.Webhooks;
using Nabu.Core.Workspaces;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Ai;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Pages;
using Nabu.Infrastructure.Storage;
using Nabu.Infrastructure.Webhooks;
using SkiaSharp;

namespace Nabu.E2ETests;

/// <summary>
/// A server for <see cref="AccessibilityTests"/>: AI on, with <see cref="FakeAi"/> as its provider, so the AI pages and
/// panels have something to show, and people may create their own accounts, so the registration page exists.
/// </summary>
public sealed class AccessibilityServerFixture(SqlServerFixture sql) : ServerFixture(sql)
{
    protected override IReadOnlyDictionary<string, string?>? Settings { get; } = new Dictionary<string, string?>
    {
        ["AI:Enabled"] = "true",
        ["AI:Default:Provider"] = "OpenAiCompatible",
        ["AI:Default:Endpoint"] = "http://ai.test/v1",
        ["AI:Default:Model"] = "test-model",
        ["AI:MonthlyTokenLimitPerWorkspace"] = "1000000",
        ["Authentication:LocalAccounts:AllowSelfRegistration"] = "true",

        // SEC-20: honey traps on, for their page and for the hidden link and field on the others.
        ["HoneyTraps:Enabled"] = "true",
        ["HoneyTraps:Alerts:To"] = "security@example.com",
    };

    protected override void ConfigureServices(IServiceCollection services) => services.AddSingleton<IAiClientFactory>(new FakeAi());
}

/// <summary>
/// A11Y-01 (ADR 0067): every page of the web app and the viewer, signed in and out, in light and in dark mode, with its
/// dialogs open, passes axe-core's WCAG 2.0, 2.1 and 2.2 level A and AA rules. A failure lists each broken rule with the
/// elements that break it, so one run says everything there is to fix.
/// </summary>
public sealed class AccessibilityTests(AccessibilityServerFixture fixture, SqlServerFixture sql) : IClassFixture<AccessibilityServerFixture>, IAsyncLifetime
{
    /// <summary>The rule sets of WCAG 2.2 level AA, which includes every rule of the levels and versions below it.</summary>
    public static readonly string[] WcagTags = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"];

    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Every_page_meets_WCAG_2_2_AA_in_light_and_dark_mode()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        var problems = new StringBuilder();

        // Signed out.
        foreach (var path in new[] { "/Account/Login", "/Account/ForgotPassword", "/Status/404" })
        {
            await CheckAsync(page, server.BaseUrl + path, problems);
        }

        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var (guideId, pageId) = await SeedAsync(server);
        var (webhookId, invitation) = await SeedAdministrationAsync(server);
        await page.GotoAsync($"{server.BaseUrl}/");
        var library = page.Url.Split('?')[0].TrimEnd('/');
        var share = await ShareLinkAsync(page, server, guideId);

        string[] signedIn =
        [
            library,
            library + "?q=desk",
            library + "/trash",
            library + "/dashboard",
            library + "/members",
            library + "/teams",
            library + "/tags",
            library + "/settings",
            library + "/redaction",
            library + "/redaction/review",
            library + "/audit",
            library + "/honeytraps",
            library + "/analytics",
            library + "/webhooks",
            library + $"/webhooks/{webhookId}",
            library + "/apikeys",
            library + "/ai",
            library + "/templates",
            $"{server.BaseUrl}/guides/{guideId}",
            $"{server.BaseUrl}/guides/{guideId}?mode=steps",
            $"{server.BaseUrl}/guides/{guideId}?mode=text",
            $"{server.BaseUrl}/guides/{guideId}/edit",
            $"{server.BaseUrl}/guides/{guideId}/analytics",
            $"{server.BaseUrl}/guides/{guideId}/redactions",
            $"{server.BaseUrl}/pages/{pageId}",
            $"{server.BaseUrl}/pages/{pageId}/edit",
            $"{server.BaseUrl}/pages/{pageId}/analytics",
            $"{server.BaseUrl}/Account/Profile",
            $"{server.BaseUrl}/Account/Notifications",
            $"{server.BaseUrl}/Account/Tokens",
            $"{server.BaseUrl}/Account/Sessions",
            $"{server.BaseUrl}/Account/TwoFactor",
            $"{server.BaseUrl}/Account/ChangePassword",
            $"{server.BaseUrl}/developers/api",
            share,
            share.Replace("/s/", "/embed/", StringComparison.Ordinal),
        ];

        foreach (var scheme in new[] { ColorScheme.Light, ColorScheme.Dark })
        {
            await page.EmulateMediaAsync(new() { ColorScheme = scheme });
            foreach (var url in signedIn)
            {
                await CheckAsync(page, url, problems, scheme);
            }

            // Dialogs and panels, open.
            await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
            await page.Locator("#share-guide").ClickAsync();
            await Assertions.Expect(page.Locator("#share-dialog")).ToHaveAttributeAsync("data-ready", "true");
            await RecordAsync(page, "share dialog", problems, scheme);

            await page.Locator("#share-dialog").PressAsync("Escape");
            await Assertions.Expect(page.Locator("#share-dialog")).ToBeHiddenAsync();
            await Assertions.Expect(page.Locator(".modal-backdrop")).ToHaveCountAsync(0);
            await page.Locator("#open-comments").ClickAsync();
            await Assertions.Expect(page.Locator("#comments-panel")).ToBeVisibleAsync();
            await RecordAsync(page, "comments panel", problems, scheme);

            await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");
            await page.Locator("body").PressAsync("?");
            await Assertions.Expect(page.Locator("#shortcuts-dialog")).ToBeVisibleAsync();
            await RecordAsync(page, "editor shortcuts", problems, scheme);
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(page.Locator("#shortcuts-dialog")).ToBeHiddenAsync();
            await Assertions.Expect(page.Locator(".modal-backdrop")).ToHaveCountAsync(0);
            await page.Locator("#open-history").ClickAsync();
            await Assertions.Expect(page.Locator("#history-panel")).ToBeVisibleAsync();
            await RecordAsync(page, "history panel", problems, scheme);

            // EDT-12: a version saved without a name, compared with the guide now, unchanged rows shown side by side.
            var versionCount = await page.Locator("#version-list .version-item").CountAsync();
            await page.Locator("#version-save-form button[type='submit']").ClickAsync();
            await Assertions.Expect(page.Locator("#version-list .version-item")).ToHaveCountAsync(versionCount + 1);
            await page.Locator("#version-list .version-item").First.GetByRole(AriaRole.Button).ClickAsync();
            await page.Locator("#version-list .version-item").First.GetByRole(AriaRole.Button, new() { Name = "Compare with now" }).ClickAsync();
            await Assertions.Expect(page.Locator("#version-compare-summary")).ToHaveTextAsync("No differences.");
            await page.Locator("#version-compare-unchanged").CheckAsync();
            await Assertions.Expect(page.Locator("#version-compare-body .version-diff-side").First).ToBeVisibleAsync();
            await RecordAsync(page, "version comparison", problems, scheme);

            // AI-02 (ADR 0062): the AI panel with a suggestion and its change, word by word.
            await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");
            await page.Locator("#open-ai").ClickAsync();
            await Assertions.Expect(page.Locator("#ai-panel")).ToBeVisibleAsync();
            if (await page.Locator("#ai-list > li").CountAsync() == 0)
            {
                await page.Locator("[data-ai-request='StepText']").ClickAsync();
            }

            await Assertions.Expect(page.Locator("#ai-list > li").First).ToBeVisibleAsync();
            await RecordAsync(page, "AI panel", problems, scheme);

            // AI-06: a document made with AI from the selected guides, asked for in a dialog.
            await page.GotoAsync(library);
            await page.GetByLabel("Select Book a desk").First.CheckAsync();
            await page.Locator("#ai-document-open").ClickAsync();
            await Assertions.Expect(page.Locator("#ai-document-instruction")).ToBeVisibleAsync();
            await RecordAsync(page, "AI document dialog", problems, scheme);

            // EDT-10 (ADR 0076): without the extension, "Capture for step N" opens a dialog that says how to get it.
            await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");
            var capture = page.GetByRole(AriaRole.Button, new() { Name = "Capture for step 1", IncludeHidden = true });
            await page.Locator(".step-card").Filter(new() { Has = capture }).GetByRole(AriaRole.Button, new() { Name = "More actions" }).ClickAsync();
            await capture.ClickAsync();
            await Assertions.Expect(page.Locator("#extension-capture-dialog")).ToBeVisibleAsync();
            await RecordAsync(page, "capture with the extension", problems, scheme);

            await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");
            await page.GetByRole(AriaRole.Button, new() { Name = "Edit image" }).First.ClickAsync();
            await Assertions.Expect(page.Locator("#image-editor")).ToHaveAttributeAsync("data-ready", "true");
            await RecordAsync(page, "image editor", problems, scheme);

            await page.GotoAsync(library);
            await page.Locator("#toggle-filters").ClickAsync();
            await Assertions.Expect(page.Locator("#library-filters")).ToBeVisibleAsync();
            await RecordAsync(page, "library filters", problems, scheme);
        }

        // Signed out, in a browser of its own: registering, an invitation, and a share link with a password (SHR-04). The
        // first-account page is only there while a server has no accounts, so it is checked on a new server.
        await ProtectAsync(page, server, guideId);
        await using var stranger = await Browser.LaunchAsync(withExtension: false);
        var anonymous = await stranger.Context.NewPageAsync();
        await using var empty = new NabuServer(sql.NewDatabaseConnectionString(), null);
        foreach (var scheme in new[] { ColorScheme.Light, ColorScheme.Dark })
        {
            await anonymous.EmulateMediaAsync(new() { ColorScheme = scheme });
            await CheckAsync(anonymous, $"{server.BaseUrl}/Account/Register", problems, scheme);
            await CheckAsync(anonymous, $"{server.BaseUrl}/Invitations/Accept?token={invitation}", problems, scheme);
            await Assertions.Expect(anonymous.GetByText(TestAccount.Owner.WorkspaceName).First).ToBeVisibleAsync();
            await CheckAsync(anonymous, share, problems, scheme);
            await Assertions.Expect(anonymous.GetByRole(AriaRole.Heading, new() { Name = "This guide is protected" })).ToBeVisibleAsync();
            await CheckAsync(anonymous, $"{empty.BaseUrl}/Setup", problems, scheme);
        }

        problems.ToString().Should().BeEmpty("every page must pass the WCAG 2.2 AA rules of axe-core");
    }

    /// <summary>
    /// A11Y-02: a person who uses only the keyboard skips to the guide, goes through it step by step, edits a step's
    /// text, and in the image editor selects the highlight, moves and widens it, adds a rectangle and places it, and
    /// applies the changes: every one of them is saved. (Moving steps with Alt and the arrow keys is EditorTests'.)
    /// </summary>
    [Fact]
    public async Task The_viewer_and_the_editor_work_with_the_keyboard_alone()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var (guideId, _) = await SeedAsync(server);

        // The viewer, one step at a time: the skip link, then the arrow keys and the buttons.
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}?mode=steps");
        await page.Keyboard.PressAsync("Tab");
        (await page.EvaluateAsync<string>("() => document.activeElement ? document.activeElement.outerHTML.slice(0, 200) : 'none'"))
            .Should().Contain("Skip to content", "the skip link is the first thing Tab reaches");
        await page.Keyboard.PressAsync("Enter");
        var position = page.Locator(".guide-slideshow-position");
        await Assertions.Expect(position).ToHaveTextAsync("1 of 3");
        await page.Keyboard.PressAsync("ArrowRight");
        await Assertions.Expect(position).ToHaveTextAsync("2 of 3");
        await TabToAsync(page, "[data-slide='next']");
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(position).ToHaveTextAsync("3 of 3");
        await Assertions.Expect(page.Locator("[data-slide='previous']")).ToBeFocusedAsync();

        // The editor: the first step's text, by Tab alone.
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4, new() { Timeout = 10_000 });
        await TabToAsync(page, ".step-card .ql-editor");
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.TypeAsync(" on the left");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(page.Locator("#save-status")).ToHaveAttributeAsync("data-state", "saved");

        // The image editor: open it, select the highlight with Tab, move it right and make it wider.
        await TabToAsync(page, "[data-action='edit-image']");
        await page.Keyboard.PressAsync("Enter");
        var modal = page.Locator("#image-editor");
        await Assertions.Expect(modal).ToHaveAttributeAsync("data-ready", "true");
        await TabToAsync(page, "#image-editor .upper-canvas");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(page.Locator("#ie-announcer")).ToContainTextAsync("Highlight");
        await page.Keyboard.PressAsync("Shift+ArrowRight");
        await page.Keyboard.PressAsync("Alt+ArrowRight");
        await page.Keyboard.PressAsync("Alt+ArrowRight");

        // EDT-13: a rectangle, added with its key, placed with the arrow keys.
        await page.Keyboard.PressAsync("r");
        await page.Keyboard.PressAsync("ArrowDown");
        await TabToAsync(page, "#ie-apply");
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(modal).ToBeHiddenAsync();
        await Assertions.Expect(page.Locator("#save-status")).ToHaveAttributeAsync("data-state", "saved");

        var json = await page.EvaluateAsync<string>("async url => await (await fetch(url)).text()", $"/api/v1/guides/{guideId}");
        System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("steps").EnumerateArray()
            .Select(s => s.GetProperty("instructionHtml").GetString() ?? string.Empty)
            .Should().Contain(h => h.Contains("button on the left", StringComparison.Ordinal), "the text typed with the keyboard was saved");
        var view = await ViewAsync(page, guideId);
        var highlight = view.GetProperty("highlight");
        (highlight.GetProperty("x").GetInt32(), highlight.GetProperty("width").GetInt32()).Should().Be((510, 162), "Shift+→ moved it ten pixels, Alt+→ twice made it two wider");
        view.GetProperty("annotations").EnumerateArray().Select(a => a.GetProperty("kind").GetString()).Should().Equal("Rectangle");
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// A11Y-06: for people who asked their system for less motion, dialogs open without fading, the folder tree opens
    /// folders at once and dragged steps do not glide.
    /// </summary>
    [Fact]
    public async Task Nothing_moves_for_people_who_asked_for_less_motion()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.Reduce });
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var (guideId, _) = await SeedAsync(server);

        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await page.Locator("#share-guide").ClickAsync();
        (await MovingAsync(page)).Should().BeEmpty("the share dialog appears without fading in");

        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}/edit");
        (await page.EvaluateAsync<int>("() => Sortable.get(document.querySelector('.step-list, #steps')).option('animation')")).Should().Be(0);

        await page.GotoAsync($"{server.BaseUrl}/");
        (await page.EvaluateAsync<bool>("() => $('#folder-tree').jstree(true).settings.core.animation === false")).Should().BeTrue();

        // Without the setting, the same things move.
        await page.EmulateMediaAsync(new() { ReducedMotion = ReducedMotion.NoPreference });
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await page.Locator("#share-guide").ClickAsync();
        (await MovingAsync(page)).Should().NotBeEmpty("Bootstrap fades dialogs in when motion is welcome");
    }

    /// <summary>The CSS animations and transitions running now, other than loading spinners.</summary>
    private static Task<string[]> MovingAsync(IPage page) => page.EvaluateAsync<string[]>("""
        () => document.getAnimations()
            .filter(a => a.playState === 'running' && !(a.effect && a.effect.target && a.effect.target.closest('.spinner-border, .spinner-grow')))
            .map(a => (a.effect && a.effect.target ? a.effect.target.className : '') + ' ' + (a.transitionProperty || a.animationName || ''))
        """);

    /// <summary>Presses Tab until the focus is on an element matching <paramref name="selector"/> (at most 80 times).</summary>
    private static async Task TabToAsync(IPage page, string selector)
    {
        for (var i = 0; i < 80; i++)
        {
            if (await page.EvaluateAsync<bool>("s => !!document.activeElement && document.activeElement.matches(s)", selector))
            {
                return;
            }

            await page.Keyboard.PressAsync("Tab");
        }

        throw new InvalidOperationException($"Tab never reached {selector}.");
    }

    private static async Task<System.Text.Json.JsonElement> ViewAsync(IPage page, Guid guideId)
    {
        var json = await page.EvaluateAsync<string>("async url => await (await fetch(url)).text()", $"/api/v1/guides/{guideId}");
        return System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("steps").EnumerateArray()
            .First(s => s.TryGetProperty("view", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Object && v.TryGetProperty("highlight", out _))
            .GetProperty("view");
    }

    /// <summary>Opens <paramref name="url"/> and adds what axe finds wrong to <paramref name="problems"/>.</summary>
    internal static async Task CheckAsync(IPage page, string url, StringBuilder problems, ColorScheme scheme = ColorScheme.Light)
    {
        var response = await page.GotoAsync(url);
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        if (response is { Ok: false } && !url.EndsWith("/Status/404", StringComparison.Ordinal))
        {
            problems.AppendLine(CultureInfo.InvariantCulture, $"{url}: answered {response.Status}");
            return;
        }

        await RecordAsync(page, url, problems, scheme);
    }

    internal static async Task RecordAsync(IPage page, string what, StringBuilder problems, ColorScheme scheme)
    {
        // A button just clicked is still hovered and changing colour; axe measures what is on the screen, so the pointer
        // moves away and the transitions finish first (loading spinners turn for ever and are not waited for).
        await page.Mouse.MoveAsync(0, 0);
        await page.WaitForFunctionAsync("""
            () => document.getAnimations().every(a => a.playState !== 'running' || (a.effect && a.effect.getTiming().iterations === Infinity))
            """);

        // Swagger UI is a third-party document viewer, shown in a light panel of its own (ADR 0064): Nabu's chrome
        // around it is checked, its insides are not Nabu's to fix.
        var context = new AxeRunContext { Exclude = [new AxeSelector("#swagger-ui")] };
        var result = await page.RunAxe(context, new AxeRunOptions
        {
            RunOnly = new RunOnlyOptions { Type = "tag", Values = [.. WcagTags] },
            ResultTypes = [ResultType.Violations],
        });
        foreach (var violation in result.Violations)
        {
            problems.AppendLine(CultureInfo.InvariantCulture, $"{what} ({scheme}): {violation.Id} ({violation.Impact}) {violation.Help}");
            foreach (var node in violation.Nodes.Take(5))
            {
                problems.AppendLine(CultureInfo.InvariantCulture, $"    {node.Target}: {node.Html}");
                var checks = (node.Any ?? []).Concat(node.All ?? []).Concat(node.None ?? []).Select(c => c.Message).Where(m => !string.IsNullOrEmpty(m));
                problems.AppendLine("      " + string.Join("; ", checks).ReplaceLineEndings(" "));
            }
        }
    }

    /// <summary>A share link anyone can open, made in the share dialog.</summary>
    private static async Task<string> ShareLinkAsync(IPage page, NabuServer server, Guid guideId)
    {
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await page.Locator("#share-guide").ClickAsync();
        var dialog = page.Locator("#share-dialog");
        await Assertions.Expect(dialog).ToHaveAttributeAsync("data-ready", "true");
        await dialog.GetByLabel("Who can open the link").SelectOptionAsync("Anyone");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Create link" }).ClickAsync();
        var link = dialog.Locator("#share-link-url");
        await Assertions.Expect(link).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("/s/[A-Za-z0-9_-]{43}$"));
        return await link.InputValueAsync();
    }

    /// <summary>SHR-04 (ADR 0060): gives the guide's share link a password, in the share dialog.</summary>
    private static async Task ProtectAsync(IPage page, NabuServer server, Guid guideId)
    {
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");
        await page.Locator("#share-guide").ClickAsync();
        var dialog = page.Locator("#share-dialog");
        await Assertions.Expect(dialog).ToHaveAttributeAsync("data-ready", "true");
        await dialog.GetByLabel("Password", new() { Exact = true }).FillAsync("correct horse battery");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Set password" }).ClickAsync();
        await Assertions.Expect(dialog.Locator("#share-status")).ToHaveTextAsync("Password set. Visitors must give it to open the link.");
    }

    /// <summary>
    /// AI on for the owner's workspace (AI-01); a webhook with a delivered, a failed and a waiting message in its log
    /// (EXT-03); and an invitation, whose token is returned, as its email would carry it (USR-04).
    /// </summary>
    private static async Task<(Guid Webhook, string Invitation)> SeedAdministrationAsync(NabuServer server)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, TestAccount.Owner.Email);
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var ct = TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        (await services.GetRequiredService<AiSettingsService>().SaveAsync(workspace, owner, new AiSettingsInput(true, false, AiProvider.None, null, null, null, null, false, null), ct))
            .Should().BeNull();

        var (created, error) = await services.GetRequiredService<WebhookService>()
            .CreateAsync(workspace, owner, new WebhookInput("Help desk", "http://127.0.0.1:9/nabu", [WebhookEvents.GuidePublished]), ct);
        created.Should().NotBeNull(error?.ToString());
        var db = services.GetRequiredService<NabuDbContext>();
        db.WebhookDeliveries.AddRange(
            new WebhookDelivery { WebhookId = created!.WebhookId, WorkspaceId = workspace, Event = WebhookEvents.GuidePublished, Payload = """{"type":"guide.published"}""", Status = WebhookDeliveryStatus.Succeeded, Attempts = 1, CreatedUtc = now.AddHours(-2), LastAttemptUtc = now.AddHours(-2), ResponseStatus = 204, DurationMs = 85 },
            new WebhookDelivery { WebhookId = created.WebhookId, WorkspaceId = workspace, Event = WebhookEvents.GuidePublished, Payload = """{"type":"guide.published"}""", Status = WebhookDeliveryStatus.Failed, Attempts = 8, CreatedUtc = now.AddHours(-1), LastAttemptUtc = now.AddMinutes(-5), ResponseStatus = 500, Error = "The receiver answered 500.", DurationMs = 40 },
            new WebhookDelivery { WebhookId = created.WebhookId, WorkspaceId = workspace, Event = WebhookEvents.GuidePublished, Payload = """{"type":"guide.published"}""", Status = WebhookDeliveryStatus.Pending, Attempts = 2, CreatedUtc = now.AddMinutes(-10), LastAttemptUtc = now.AddMinutes(-2), NextAttemptUtc = now.AddMinutes(10), Error = "Connection refused" });

        // The token and its hash, made as the server makes them (SecretTokens): only the hash is stored.
        var token = System.Buffers.Text.Base64Url.EncodeToString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        db.Invitations.Add(new Invitation
        {
            WorkspaceId = workspace,
            Email = "newcomer@example.com",
            NormalizedEmail = "NEWCOMER@EXAMPLE.COM",
            Role = WorkspaceRole.Editor,
            TokenHash = System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(token)),
            InvitedByUserId = owner,
            CreatedUtc = now,
            ExpiresUtc = now + Invitation.Lifetime,
        });

        // SEC-20: something in each table of the honey traps page.
        var caught = new HoneyTrapIncident { OccurredUtc = now, Trap = HoneyTrapKind.DecoyAddress, What = "/.env", Method = "GET", ClientIp = "203.0.113.7", UserAgent = "scanner/1.0", AddressBlocked = true, Alert = HoneyTrapAlert.Sent };
        var service = new Nabu.Infrastructure.Identity.NabuUser { UserName = "nabu-api-key-a11y", NormalizedUserName = "NABU-API-KEY-A11Y", DisplayName = "Nightly export", IsServiceAccount = true, CreatedUtc = now };
        db.Users.Add(service);
        db.HoneyTrapIncidents.AddRange(caught, new HoneyTrapIncident { OccurredUtc = now, Trap = HoneyTrapKind.HiddenLink, What = "/backup-archive/…", UserId = service.Id, Restraint = HoneyTrapRestraint.FollowedLink, Alert = HoneyTrapAlert.Sent });
        db.AccessBlocks.AddRange(
            new AccessBlock { Network = "203.0.113.7", Trap = caught.Trap, IncidentId = caught.Id, CreatedUtc = now, ExpiresUtc = now.AddDays(7) },
            new AccessBlock { UserId = service.Id, Trap = caught.Trap, IncidentId = caught.Id, CreatedUtc = now });
        await db.SaveChangesAsync(ct);
        return (created.WebhookId, token);
    }

    /// <summary>A guide with a section, a screenshot, a callout and a text step, and a page from a template.</summary>
    private static async Task<(Guid Guide, Guid Page)> SeedAsync(NabuServer server)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, TestAccount.Owner.Email);
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var ct = TestContext.Current.CancellationToken;
        var now = DateTime.UtcNow;
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, ct);
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = "Book a desk", SourceDomain = "desks.example.com", CreatedUtc = now, UpdatedUtc = now };
        var image = await services.GetRequiredService<IImageProcessor>()
            .ProcessAsync(new MemoryStream(TestData.Screenshot(SKColors.SteelBlue, 1280, 720)), new ImageProcessingOptions { Lossless = true }, ct);
        var key = await services.GetRequiredService<ContentStore>().StoreAsync(image.Data, "webp", ct);
        guide.Steps.Add(new Step { GuideId = guide.Id, SortOrder = 0, Kind = StepKind.Section, InstructionHtml = "<p>Find a desk</p>", InstructionText = "Find a desk", CreatedUtc = now, UpdatedUtc = now });
        guide.Steps.Add(new Step
        {
            GuideId = guide.Id,
            SortOrder = 1,
            ActionType = StepActionType.Click,
            InstructionHtml = "<p>Click the <strong>Book a desk</strong> button</p>",
            InstructionText = "Click the Book a desk button",
            ImageBlobKey = key,
            ImageWidth = image.Width,
            ImageHeight = image.Height,
            ViewJson = new StepView { Highlight = new ImageRect(500, 300, 160, 50) }.ToJson(),
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        guide.Steps.Add(new Step { GuideId = guide.Id, SortOrder = 2, Kind = StepKind.Callout, CalloutStyle = CalloutStyle.Tip, InstructionHtml = "<p>Desks by a window go first.</p>", InstructionText = "Desks by a window go first.", CreatedUtc = now, UpdatedUtc = now });
        // EDT-07 (ADR 0077): a step whose text holds a callout, checked in the viewer and the editor.
        guide.Steps.Add(new Step
        {
            GuideId = guide.Id,
            SortOrder = 3,
            ActionType = StepActionType.Manual,
            InstructionHtml = "<p>Confirm the booking.</p><div class=\"nabu-callout\" data-callout=\"warning\"><p>Unconfirmed bookings are <a href=\"https://desks.example.com/help\">released</a> at noon.</p></div>",
            InstructionText = "Confirm the booking. Unconfirmed bookings are released at noon.",
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        var db = services.GetRequiredService<NabuDbContext>();
        db.Guides.Add(guide);
        await db.SaveChangesAsync(ct);

        var created = await services.GetRequiredService<PageService>().CreateAsync(workspace, owner, WorkspaceRole.Owner, "Office handbook", folder, PageTemplates.Onboarding, ct);
        created.Succeeded.Should().BeTrue();
        return (guide.Id, created.Value!.Id);
    }
}
