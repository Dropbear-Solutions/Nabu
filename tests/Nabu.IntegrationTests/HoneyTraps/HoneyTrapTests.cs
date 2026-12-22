using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.HoneyTraps;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using Nabu.IntegrationTests.Workspaces;

namespace Nabu.IntegrationTests.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): whoever touches a honey trap is blocked: their account when they are signed in, otherwise their IP
/// address, on this server at once and on Cloudflare's Zero Trust list, and an alert goes out. Nobody can get someone else
/// blocked by leading their browser to one, and the Owners of the server's workspace let people back in. Each test has
/// addresses and people of its own.
/// </summary>
public sealed class HoneyTrapTests(HoneyTrapFixture app) : IClassFixture<HoneyTrapFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NabuAppFactory Factory => app.Factory;

    [Fact]
    public async Task A_stranger_who_asks_for_a_decoy_address_is_blocked_here_and_at_Cloudflare_and_an_alert_goes_out()
    {
        const string Address = "203.0.113.10";
        using var scanner = Factory.From(Address);
        scanner.Client.DefaultRequestHeaders.Add("User-Agent", "scanner/1.0");

        var caught = await scanner.GetAsync("/.env?x=1");

        caught.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await caught.TextAsync()).Should().Contain("Your IP address is blocked").And.Contain(Address, "someone blocked by mistake can say which address it is");
        caught.Headers.CacheControl!.NoStore.Should().BeTrue();

        // Nothing at all from now on: no page, no file, no API.
        foreach (var url in new[] { "/Account/Login", "/", "/lib/bootstrap/dist/css/bootstrap.min.css", "/health/live", "/robots.txt" })
        {
            (await scanner.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Forbidden, url);
        }

        var api = await scanner.GetAsync("/api/v1/server");
        api.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        api.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var neighbour = Factory.From("203.0.113.11");
        (await neighbour.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.OK);

        var alert = (await Factory.AlertsAsync(Address)).Should().ContainSingle().Subject;
        alert.Subject.Should().Be($"[ALERT] Honey trap triggered by {Address}: address blocked");
        alert.TextBody.Should().Contain("What: GET /.env?x=1").And.Contain("Who: Nobody was signed in").And.Contain($"IP address: {Address}").And.Contain("scanner/1.0")
            .And.Contain($"The address, at Cloudflare: It is on the Zero Trust list \"{HoneyTrapApp.ListName}\".")
            .And.Contain("[ALERT] Nabu at nabu.test")
            .And.Contain("https://nabu.test/w/acme/honeytraps");
        app.Cloudflare.On(HoneyTrapApp.ListName).Should().Contain(Address);

        var block = await Factory.BlockOfAsync(Address);
        block!.ExpiresUtc.Should().BeCloseTo(DateTime.UtcNow.AddDays(7), TimeSpan.FromMinutes(5));
        block.CloudflareUtc.Should().NotBeNull();

        // The people who run the server read it in the audit log too.
        var audit = await app.Owner.OpenAsync("/w/acme/audit?action=honey_trap.triggered");
        audit.QuerySelectorAll("#audit-log tbody tr").Should().ContainSingle(r => r.TextContent.Contains(Address))
            .Which.TextContent.Should().Contain("Honey trap triggered").And.Contain("Someone not signed in").And.Contain("DecoyAddress").And.Contain("address");
        Factory.Logs.AllText.Should().NotContain(FakeCloudflare.Token);
    }

    [Fact]
    public async Task Someone_signed_in_has_their_account_blocked_and_their_address_left_alone_until_an_Owner_lets_them_back_in()
    {
        const string Address = "203.0.113.20";
        const string Email = "mia@example.com";
        var userId = await Factory.AddMemberAsync(app.AcmeId, Email, WorkspaceRole.Editor);
        using var mia = Factory.From(Address);
        await mia.SignInAsync(Email);
        var token = await mia.CreateTokenAsync("Script", [ApiScopes.GuidesRead]);
        var (access, refresh) = await Factory.ExtensionSignInAsync(mia);
        (await Factory.ApiGetAsync(token, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        var caught = await mia.GetAsync("/wp-login.php");

        caught.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await caught.TextAsync()).Should().Contain("Your account is blocked").And.NotContain(Address);

        // Signed out everywhere, and refused however the account is used.
        TestBrowser.Location(await mia.GetAsync("/Account/Profile")).Should().StartWith("/Account/Login");
        (await Factory.QueryAsync(db => db.UserSessions.AnyAsync(s => s.UserId == userId, Ct))).Should().BeFalse();
        var script = await Factory.ApiGetAsync(token, "/api/v1/me");
        script.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await script.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString().Should().Be("Your account is blocked");
        (await Factory.BearerGetAsync(access, "/api/v1/me")).StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        (await Factory.RefreshAsync(refresh)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Only someone who knows the password learns why they cannot sign in.
        await mia.SignInAsync(Email, "Wrong-password-1");
        (await mia.OpenAsync("/Account/Login")).QuerySelector("#account-blocked").Should().BeNull();
        await mia.OpenAsync("/Account/Login");
        var refused = await mia.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = Email, ["Input.Password"] = AccountScenarios.Password });
        refused.QuerySelector("#account-blocked").Should().NotBeNull();

        // Nobody else at that address is shut out, here or at Cloudflare.
        using var colleague = Factory.From(Address);
        (await colleague.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Factory.BlockOfAsync(Address)).Should().BeNull();
        var alert = (await Factory.AlertsAsync(Email)).Should().ContainSingle().Subject;
        alert.Subject.Should().Be($"[ALERT] Honey trap triggered by {Email}: account blocked");
        alert.TextBody.Should().Contain($"Who: mia ({Email})").And.Contain($"IP address: {Address}").And.NotContain("at Cloudflare");
        (app.Cloudflare.Lists.Count == 0 || !app.Cloudflare.On(HoneyTrapApp.ListName).Contains(Address)).Should().BeTrue();
        (await Factory.AuditAsync(userId)).Should().ContainSingle(e => e.Action == "honey_trap.triggered").Which.Details.Should().Contain("blocked", "user");

        // The Owner lets them back in, and what was only refused works again.
        var page = await app.Owner.OpenAsync("/w/acme/honeytraps");
        page.QuerySelector("#blocked-accounts")!.TextContent.Should().Contain(Email);
        var letIn = await app.Owner.SubmitAsync(app.Owner.FormNear("form[action*='handler=Unblock']", Email));
        page = await app.Owner.OpenAsync(TestBrowser.Location(letIn));
        app.Owner.Messages().Should().Contain($"{Email} is let back in.");
        (page.QuerySelector("#blocked-accounts")?.TextContent ?? string.Empty).Should().NotContain(Email);
        (await Factory.ApiGetAsync(token, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await mia.SignInAsync(Email)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await mia.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Factory.AuditAsync(userId)).Should().ContainSingle(e => e.Action == "honey_trap.user_unblocked").Which.ActorUserId.Should().Be(await Factory.UserIdAsync("owner@example.com"));
    }

    [Fact]
    public async Task An_API_key_is_blocked_like_a_person()
    {
        var key = await app.Owner.CreateKeyAsync("acme", "Reports", WorkspaceRole.Viewer, [ApiScopes.GuidesRead]);

        (await Factory.ApiGetAsync(key, "/api/v1/internal/users")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await Factory.ApiGetAsync(key, "/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Factory.AlertsAsync("Reports")).Should().ContainSingle().Which.Subject.Should().Be("[ALERT] Honey trap triggered by Reports: account blocked");
    }

    [Fact]
    public async Task A_blocked_person_cannot_sign_in_with_Microsoft_either()
    {
        const string Email = "noor@fabrikam.com";
        await app.Owner.InviteAsync(Factory, Email, WorkspaceRole.Viewer);
        var identity = FakeMicrosoftUser.In(FakeMicrosoft.Fabrikam, Email);
        using var noor = Factory.From("203.0.113.25");
        await noor.SignInWithMicrosoftAsync(app.Microsoft, identity);
        (await noor.MeAsync())!.Email.Should().Be(Email);

        (await noor.GetAsync("/.git/config")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var page = await noor.SignInWithMicrosoftAsync(app.Microsoft, identity);
        page.Body!.TextContent.Should().Contain("Your account is blocked");
        (await noor.MeAsync()).Should().BeNull();
        (await Factory.AuditAsync(await Factory.UserIdAsync(Email))).Should().Contain(e => e.Action == "user.sign_in_failed" && e.Details["reason"] == "blocked");
    }

    [Fact]
    public async Task A_scanner_that_asks_for_many_decoys_at_once_is_one_incident_and_one_alert()
    {
        const string Address = "203.0.113.30";
        using var scanner = Factory.From(Address);
        string[] decoys = ["/.env", "/.git/config", "/wp-login.php", "/phpmyadmin/", "/actuator/env", "/backup.sql", "/xmlrpc.php", "/web.config"];

        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => scanner.GetAsync(decoys[i % decoys.Length])));

        answers.Should().OnlyContain(a => a.StatusCode == HttpStatusCode.Forbidden);
        (await Factory.IncidentsAsync(Address)).Should().ContainSingle();
        (await Factory.AlertsAsync(Address)).Should().ContainSingle();
    }

    [Fact]
    public async Task An_IPv6_visitor_cannot_come_back_from_another_address_of_their_network()
    {
        using var scanner = Factory.From("2001:db8:5:6::1");
        (await scanner.GetAsync("/.aws/credentials")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var again = Factory.From("2001:db8:5:6:ffff::99");
        (await again.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var other = Factory.From("2001:db8:5:7::1");
        (await other.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.OK);
        await Factory.RunJobsAsync();
        app.Cloudflare.On(HoneyTrapApp.ListName).Should().Contain("2001:db8:5:6::/64");
    }

    [Fact]
    public async Task A_crawler_that_follows_the_hidden_link_is_blocked_and_robots_txt_had_warned_it()
    {
        const string Address = "203.0.113.40";
        using var crawler = Factory.From(Address);
        var robots = await (await crawler.GetAsync("/robots.txt")).TextAsync();
        robots.Should().Contain("User-agent: *").And.Contain("Disallow: /backup-archive/");
        var link = (await crawler.OpenAsync("/Account/Login")).QuerySelectorAll("a[href^='/backup-archive/']").Should().ContainSingle().Subject;
        link.HasAttribute("hidden").Should().BeTrue("nobody sees it, screen readers included");

        // A browser, or an add-on of it, that loads every link of a page ahead of time is no crawler, and its person knows nothing of it.
        (await crawler.LedToAsync(link.GetAttribute("href")!, "same-origin", "empty", "prefetch")).StatusCode.Should().NotBe(HttpStatusCode.Forbidden);
        (await Factory.IncidentsAsync(Address)).Should().BeEmpty();

        (await crawler.GetAsync(link.GetAttribute("href")!)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await Factory.IncidentsAsync(Address)).Should().ContainSingle().Which.Trap.Should().Be(HoneyTrapKind.HiddenLink);
        (await crawler.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>Someone who wants a colleague blocked sends them the link, or writes it in a guide.</summary>
    [Fact]
    public async Task A_copy_of_someone_elses_hidden_link_blocks_nobody()
    {
        using var attacker = Factory.From("203.0.113.41");
        var copy = (await attacker.OpenAsync("/Account/Login")).QuerySelector("a[href^='/backup-archive/']")!.GetAttribute("href")!;
        await Factory.AddMemberAsync(app.AcmeId, "vera@example.com", WorkspaceRole.Viewer);
        using var victim = Factory.From("203.0.113.42");
        await victim.SignInAsync("vera@example.com");

        (await victim.LedToAsync(copy, "same-origin", "document")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await victim.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        var incident = (await Factory.IncidentsAsync("203.0.113.42")).Should().ContainSingle().Subject;
        (incident.UserBlocked, incident.AddressBlocked, incident.Restraint).Should().Be((false, false, HoneyTrapRestraint.FollowedLink));
        (await Factory.AlertsAsync("vera@example.com")).Should().ContainSingle().Which.Subject.Should().EndWith("nobody blocked");
    }

    /// <summary><c>&lt;img src="https://nabu.example.com/.env"&gt;</c> on any page would otherwise have all its readers blocked.</summary>
    [Fact]
    public async Task Another_sites_page_cannot_have_its_readers_blocked()
    {
        const string Address = "203.0.113.45";
        await Factory.AddMemberAsync(app.AcmeId, "wim@example.com", WorkspaceRole.Viewer);
        using var reader = Factory.From(Address);
        await reader.SignInAsync("wim@example.com");

        (await reader.LedToAsync("/.env", "cross-site", "image")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await reader.LedToAsync("/.env", "cross-site", "iframe")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Factory.IncidentsAsync(Address)).Should().BeEmpty("the reader did not even know");

        (await reader.LedToAsync("/.env", "cross-site", "document")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await reader.LedToAsync("/.env", "cross-site", "document")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Factory.IncidentsAsync(Address)).Should().ContainSingle("a link that was followed is reported, once").Which.Restraint.Should().Be(HoneyTrapRestraint.FollowedLink);

        // Typed, it is their own doing.
        (await reader.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await reader.LedToAsync("/.env", "none", "document")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("/Account/Login", "203.0.113.50")]
    [InlineData("/Account/ForgotPassword", "203.0.113.51")]
    [InlineData("/Account/ResendConfirmation", "203.0.113.52")]
    public async Task A_bot_that_fills_in_the_field_nobody_sees_is_blocked_and_its_form_goes_nowhere(string path, string address)
    {
        using var person = Factory.From("203.0.113.59");
        var form = (await person.OpenAsync(path)).QuerySelector("main form")!;
        form.QuerySelector("input[name=Website]")!.Closest("div")!.HasAttribute("hidden").Should().BeTrue();
        var email = path == "/Account/Login" ? "Input.Email" : "Email";
        var values = new Dictionary<string, string?> { [email] = "owner@example.com", ["Input.Password"] = AccountScenarios.Password };
        (await person.SubmitAsync("main form", values)).StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Redirect);

        using var bot = Factory.From(address);
        await bot.OpenAsync(path);
        values["Website"] = "https://spam.example";
        (await bot.SubmitAsync("main form", values)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var incident = (await Factory.IncidentsAsync(address)).Should().ContainSingle().Subject;
        (incident.Trap, incident.What, incident.UserId).Should().Be((HoneyTrapKind.HiddenField, path, null));
        (await bot.GetAsync("/")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "the right password did not sign it in");
    }

    [Fact]
    public async Task Signing_in_with_a_planted_account_gets_the_usual_answer_and_then_nothing_more()
    {
        const string Address = "203.0.113.60";
        using var intruder = Factory.From(Address);
        await intruder.OpenAsync("/Account/Login");

        var answer = await intruder.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Input.Email"] = HoneyTrapFixture.DecoyAccount, ["Input.Password"] = "Found-in-a-file-1" });

        answer.QuerySelector(".alert-danger")!.TextContent.Should().Contain("The email address or password is incorrect");
        (await intruder.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Factory.AlertsAsync(Address)).Should().ContainSingle().Which.TextBody.Should().Contain("Decoy account").And.NotContain("Found-in-a-file-1");

        using var resetter = Factory.From("203.0.113.61");
        await resetter.OpenAsync("/Account/ForgotPassword");
        await resetter.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Email"] = HoneyTrapFixture.DecoyAccount });
        (await resetter.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_address_that_someone_has_an_account_with_is_never_bait()
    {
        await Factory.AddMemberAsync(app.AcmeId, HoneyTrapFixture.RealAccount, WorkspaceRole.Viewer);
        using var rita = Factory.From("203.0.113.62");

        await rita.SignInAsync(HoneyTrapFixture.RealAccount, "Mistyped-password-1");
        (await rita.SignInAsync(HoneyTrapFixture.RealAccount)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await Factory.IncidentsAsync("203.0.113.62")).Should().BeEmpty();
    }

    [Fact]
    public async Task Calling_the_API_with_a_planted_token_blocks_the_caller_and_tells_only_its_start()
    {
        const string Address = "203.0.113.70";
        using var intruder = Factory.From(Address);
        using var call = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v1/guides", UriKind.Relative));
        call.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", app.DecoyToken);

        (await intruder.Client.SendAsync(call, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "as for any token that does not work");

        (await intruder.GetAsync("/api/v1/server")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Factory.AlertsAsync(Address)).Should().ContainSingle().Which.TextBody.Should().Contain(app.DecoyToken[..13] + "…").And.NotContain(app.DecoyToken);
    }

    [Fact]
    public async Task Opening_a_planted_guide_blocks_the_reader_and_seeing_it_in_the_library_does_not()
    {
        var ownerId = await Factory.UserIdAsync("owner@example.com");
        var folder = await Factory.CreateFolderAsync(app.AcmeId, ownerId, "Passwords");
        await GuideData.ExecuteAsync(Factory, db =>
        {
            var now = DateTime.UtcNow;
            db.Guides.Add(new Guide { Id = app.DecoyGuideId, WorkspaceId = app.AcmeId, OwnerId = ownerId, FolderId = folder.Id, Title = "Domain admin passwords", Status = GuideStatus.Published, CreatedUtc = now, UpdatedUtc = now });
            return Task.CompletedTask;
        });
        await Factory.AddMemberAsync(app.AcmeId, "yan@example.com", WorkspaceRole.Editor);
        using var yan = Factory.From("203.0.113.75");
        await yan.SignInAsync("yan@example.com");

        (await yan.OpenAsync("/w/acme")).Body!.TextContent.Should().Contain("Domain admin passwords");
        await yan.GetAsync($"/guides/{app.DecoyGuideId}/thumbnail");
        (await yan.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{app.DecoyGuideId}/favourite")).IsSuccessStatusCode.Should().BeTrue();
        (await yan.LedToAsync($"/guides/{app.DecoyGuideId}", "same-origin", "empty", "prefetch")).StatusCode.Should().Be(HttpStatusCode.OK, "the browser loaded it ahead of time");
        (await Factory.IncidentsAsync("203.0.113.75")).Should().BeEmpty();

        (await yan.GetAsync($"/guides/{app.DecoyGuideId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        TestBrowser.Location(await yan.GetAsync("/w/acme")).Should().StartWith("/Account/Login");
        (await Factory.AlertsAsync("yan@example.com")).Should().ContainSingle().Which.TextBody.Should().Contain("What: GET Domain admin passwords");
        (await app.Owner.GetAsync($"/guides/{app.DecoyGuideId}")).StatusCode.Should().Be(HttpStatusCode.OK, "whoever planted it can look after it");
    }

    [Fact]
    public async Task Everything_that_reads_a_guide_or_page_counts_as_opening_it()
    {
        var opening = Factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.Metadata.Any(m => m.GetType().Name == "OpensItemAttribute"))
            .Select(e => e.RoutePattern.RawText!.Trim('/'))
            .Distinct();

        opening.Should().BeEquivalentTo(
            "guides/{guideId:guid}", "guides/{guideId:guid}/edit", "guides/{guideId:guid}/print",
            "pages/{pageId:guid}", "pages/{pageId:guid}/edit",
            "api/v1/guides/{guideId:guid}", "api/v1/guides/{guideId:guid}/exports", "api/v1/pages/{pageId:guid}", "api/v1/pages/{pageId:guid}/exports");
        await Task.CompletedTask;
    }

    [Fact]
    public void No_built_in_decoy_is_an_address_of_Nabus_own()
    {
        var decoys = new DecoyAddresses(DecoyAddresses.BuiltIn);

        Factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Select(e => "/" + e.RoutePattern.RawText!.TrimStart('/'))
            .Where(decoys.Contains).Should().BeEmpty();
    }

    [Fact]
    public async Task An_address_on_a_private_network_is_reported_once_and_never_blocked()
    {
        const string Address = "10.20.30.40";
        using var visitor = Factory.From(Address);

        for (var i = 0; i < 3; i++)
        {
            TestBrowser.Location(await visitor.GetAsync("/.env")).Should().StartWith("/Account/Login", "as for any address nobody has, for someone not signed in");
        }

        (await visitor.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.OK, "it may be a proxy's, with everybody behind it");
        (await Factory.IncidentsAsync(Address)).Should().ContainSingle().Which.Restraint.Should().Be(HoneyTrapRestraint.LocalAddress);
        (await Factory.AlertsAsync(Address)).Should().ContainSingle().Which.TextBody.Should().Contain("Why: The address is on a private network or is a proxy's");
    }

    [Fact]
    public async Task An_account_that_is_never_blocked_is_reported()
    {
        await Factory.AddMemberAsync(app.AcmeId, "breakglass@example.com", WorkspaceRole.Owner);
        using var admin = Factory.From("203.0.113.80");
        await admin.SignInAsync("breakglass@example.com");

        (await admin.GetAsync("/.env")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await admin.GetAsync("/Account/Profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Factory.AlertsAsync("breakglass@example.com")).Should().ContainSingle().Which.TextBody.Should().Contain("Why: They are on the list of those who are never blocked.");
    }

    [Fact]
    public async Task Only_the_Owners_of_the_servers_workspace_see_the_page_and_let_people_back_in()
    {
        const string Address = "203.0.113.90";
        using var scanner = Factory.From(Address);
        await scanner.GetAsync("/.env");
        await Factory.RunJobsAsync();
        app.Cloudflare.On(HoneyTrapApp.ListName).Should().Contain(Address);
        var blockId = (await Factory.BlockOfAsync(Address))!.Id;

        await Factory.AddMemberAsync(app.AcmeId, "abe@example.com", WorkspaceRole.Admin);
        using var admin = Factory.From("203.0.113.91");
        await admin.SignInAsync("abe@example.com");
        (await admin.OpenAsync("/w/acme/audit")).QuerySelector("#admin-menu")!.TextContent.Should().NotContain("Honey traps");
        (await admin.GetAsync("/w/acme/honeytraps")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PostAsync($"/w/acme/honeytraps?handler=Unblock&id={blockId}", new Dictionary<string, string?>())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await scanner.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var page = await app.Owner.OpenAsync("/w/acme/honeytraps");
        page.QuerySelector("#admin-menu")!.TextContent.Should().Contain("Honey traps");
        page.QuerySelector("#cloudflare-state")!.TextContent.Should().Contain("brought up to date on");
        page.QuerySelectorAll("#incidents tbody tr").Should().Contain(r => r.TextContent.Contains(Address) && r.TextContent.Contains("/.env"));
        page.QuerySelectorAll("a").Select(a => a.GetAttribute("href")).Should().NotContain(h => h != null && h.Contains(".env"), "clicking the bait would trigger the trap");
        page.QuerySelectorAll("#traps li").Should().HaveCount(6).And.OnlyContain(li => li.TextContent.Contains("Set"));

        (await app.Owner.SubmitAsync($"form[action*='{blockId}']")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await scanner.GetAsync("/Account/Login")).StatusCode.Should().Be(HttpStatusCode.OK);
        await Factory.RunJobsAsync();
        app.Cloudflare.On(HoneyTrapApp.ListName).Should().NotContain(Address);
        (await app.Owner.OpenAsync("/w/acme/audit?action=honey_trap.address_unblocked")).QuerySelector("#audit-log")!.TextContent.Should().Contain(Address);
    }

    [Fact]
    public async Task What_a_person_triggered_is_part_of_their_data_and_erased_with_it()
    {
        var userId = await Factory.AddMemberAsync(app.AcmeId, "zoe@example.com", WorkspaceRole.Viewer);
        using var zoe = Factory.From("203.0.113.95");
        await zoe.SignInAsync("zoe@example.com");
        await zoe.GetAsync("/phpinfo.php");
        await Factory.RunJobsAsync();

        await using var scope = Factory.Services.CreateAsyncScope();
        var data = scope.ServiceProvider.GetRequiredService<PersonalDataService>();
        using var export = new MemoryStream();
        await data.ExportAsync(userId, export, Ct);
        using var json = PersonalDataExport.Json(export.ToArray());
        var incident = json.RootElement.GetProperty("honeyTraps").EnumerateArray().Should().ContainSingle().Subject;
        incident.GetProperty("trap").GetString().Should().Be("DecoyAddress");
        incident.GetProperty("address").GetString().Should().Be("203.0.113.95");
        json.RootElement.GetProperty("blockedUtc").GetString().Should().NotBeNullOrEmpty();

        (await data.EraseAsync(userId, null, Nabu.Core.Events.UserErased.ByOperator, null, Ct)).Succeeded.Should().BeTrue();
        (await Factory.IncidentsAsync("203.0.113.95")).Should().BeEmpty();
        (await Factory.BlockOfAsync(userId)).Should().BeNull();
    }
}
