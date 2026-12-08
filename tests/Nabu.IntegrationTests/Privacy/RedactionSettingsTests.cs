using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Dom;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Privacy;
using Nabu.Infrastructure.Privacy;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using static Nabu.IntegrationTests.Recordings.Recorder;

namespace Nabu.IntegrationTests.Privacy;

/// <summary>
/// PRV-03, PRV-05 and PRV-07 (ADR 0042, ADR 0043): the workspace's redaction page and its API, for Owners and Admins
/// only. A detector turned off is no longer used, a custom pattern masks step text, an invalid one is refused with the
/// reason, keeping no original deletes the originals kept (once confirmed) and is audited, and the tester shows what
/// would be masked, safely even for a pattern that never finishes.
/// </summary>
public sealed class RedactionSettingsTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private const string Settings = "/api/v1/workspace/redaction";
    private const string Rules = Settings + "/rules";
    private const string Tester = Settings + "/test";
    private const string Page = "/w/acme/redaction";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ada => app.Browser(GuideFixture.Ada);

    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    [Fact]
    public async Task Only_owners_and_admins_read_or_change_the_redaction_settings()
    {
        var rule = await CreateRuleAsync("Pattern", "Badge numbers", @"BDG-\d{4}");
        try
        {
            foreach (var email in new[] { GuideFixture.Ed, GuideFixture.Vic })
            {
                var member = app.Browser(email);
                (await member.SendJsonAsync(HttpMethod.Get, Settings, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden, email);
                (await member.SendJsonAsync(HttpMethod.Put, Settings, new { phones = false })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
                (await member.SendJsonAsync(HttpMethod.Get, Rules, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
                (await member.SendJsonAsync(HttpMethod.Get, $"{Rules}/{rule}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
                (await member.SendJsonAsync(HttpMethod.Post, Rules, new { kind = "Pattern", name = "Mine", value = "x" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
                (await member.SendJsonAsync(HttpMethod.Patch, $"{Rules}/{rule}", new { enabled = false })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
                (await member.SendJsonAsync(HttpMethod.Delete, $"{Rules}/{rule}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
                (await member.SendJsonAsync(HttpMethod.Post, Tester, new { sample = "anna@example.com" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
                TestBrowser.Location(await member.GetAsync(Page)).Should().StartWith("/Account/AccessDenied");
                (await member.OpenAsync("/")).QuerySelector($"nav a[href='{Page}']").Should().BeNull("only admins have the link");
            }

            (await app.Browser(GuideFixture.Olive).SendJsonAsync(HttpMethod.Get, Settings, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await Ada.SendJsonAsync(HttpMethod.Get, $"{Rules}/{rule}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await Ada.OpenAsync("/")).QuerySelector($"nav a[href='{Page}']")!.TextContent.Should().Be("Redaction");
            (await Ada.OpenAsync(Page)).QuerySelector("h1")!.TextContent.Should().Be("Redaction");

            // The owner of another workspace has her own settings, never Acme's: its rules are not found, and naming
            // Acme as her workspace is refused, as on every workspace admin endpoint.
            var mallory = app.Browser(GuideFixture.Mallory);
            (await mallory.SendJsonAsync(HttpMethod.Get, Settings, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonAsync(await mallory.SendJsonAsync(HttpMethod.Get, Rules, antiforgery: false))).EnumerateArray().Should().BeEmpty();
            (await mallory.SendJsonAsync(HttpMethod.Get, $"{Rules}/{rule}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await mallory.SendJsonAsync(HttpMethod.Patch, $"{Rules}/{rule}", new { enabled = false })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await mallory.SendJsonAsync(HttpMethod.Delete, $"{Rules}/{rule}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var acme = new Dictionary<string, string> { ["X-Nabu-Workspace"] = (await app.Factory.WorkspaceIdAsync(GuideFixture.Acme)).ToString() };
            (await mallory.SendJsonAsync(HttpMethod.Get, Rules, antiforgery: false, headers: acme)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await mallory.GetAsync(Page)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Ada.SendJsonAsync(HttpMethod.Get, $"{Rules}/{rule}", antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.OK, "nothing happened to it");
        }
        finally
        {
            await DeleteRuleAsync(rule);
        }
    }

    [Fact]
    public async Task A_detector_turned_off_is_no_longer_used()
    {
        const string text = "Write to anna@example.com or call +44 20 7946 0958";
        (await RedactionAsync()).Mask(text).Should().Be("Write to •••••• or call ••••••");
        var since = DateTime.UtcNow;
        try
        {
            var saved = await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { phones = false });
            saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
            var body = await JsonAsync(saved);
            body.GetProperty("settings").GetProperty("phones").GetBoolean().Should().BeFalse();
            body.GetProperty("settings").GetProperty("emails").GetBoolean().Should().BeTrue("what is left out stays as it is");
            body.GetProperty("originalsDeleted").GetInt32().Should().Be(0);

            var redaction = await RedactionAsync();
            redaction.Detection!.Phones.Should().BeFalse();
            redaction.Mask(text).Should().Be("Write to •••••• or call +44 20 7946 0958");
            SensitiveText.MaskText(text, redaction.Detection).Should().Be(redaction.Mask(text));

            // ADM-04: which detector changed, with the policy and review time before and after; nothing else.
            var changed = JsonDocument.Parse((await EventsSinceAsync("workspace.redaction_settings_changed", since)).Should().ContainSingle().Subject).RootElement;
            changed.GetProperty("detectors").EnumerateObject().Select(p => (p.Name, p.Value.GetString())).Should().Equal(("phones", "off"));
            changed.GetProperty("previousOriginalsPolicy").GetString().Should().Be("KeepForAdmins");
            changed.GetProperty("originalsPolicy").GetString().Should().Be("KeepForAdmins");
            changed.GetProperty("reviewDays").GetInt32().Should().Be(Core.Workspaces.Workspace.DefaultRedactionReviewDays);
            changed.GetProperty("auditDetails").TryGetProperty("originalsDeleted", out _).Should().BeFalse("no originals were deleted");

            // Saving the same again changes nothing and is not audited again.
            (await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { phones = false })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await EventsSinceAsync("workspace.redaction_settings_changed", since)).Should().ContainSingle();

            // Automatic redaction off: nothing is found or masked at all, and the tester says why.
            await Ada.OpenAsync(Page);
            var off = await Ada.SubmitAsync("#detectors-form", new Dictionary<string, string?> { ["Detectors.Enabled"] = "false" });
            TestBrowser.Location(off).Should().Be(Page + "#automatic");
            (await RedactionAsync()).Detection.Should().BeNull();
            (await RedactionAsync()).Mask(text).Should().Be(text);
            var tested = await JsonAsync(await Ada.SendJsonAsync(HttpMethod.Post, Tester, new { sample = text }));
            tested.GetProperty("redactionOff").GetBoolean().Should().BeTrue();
            tested.GetProperty("masked").GetString().Should().Be(text);

            // The page shows the switches as saved.
            var page = await Ada.OpenAsync(Page);
            Ada.Messages().Should().Contain("Settings saved.");
            page.QuerySelector("#redaction-enabled")!.HasAttribute("checked").Should().BeFalse();
            page.QuerySelector("#detector-phones")!.HasAttribute("checked").Should().BeFalse();
            page.QuerySelector("#detector-emails")!.HasAttribute("checked").Should().BeTrue("each detector keeps its own setting");
        }
        finally
        {
            (await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { enabled = true, emails = true, phones = true, cardNumbers = true, ibans = true, apiKeys = true, nationalIdFormats = NationalIds.DefaultFormats }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_custom_pattern_masks_the_text_of_new_steps()
    {
        var since = DateTime.UtcNow;
        var created = await Ada.SendJsonAsync(HttpMethod.Post, Rules, new { kind = "pattern", name = "  Employee   numbers ", value = @"EMP-\d{5}" });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var rule = await JsonAsync(created);
        var ruleId = rule.GetProperty("id").GetGuid();
        created.Headers.Location!.OriginalString.Should().Be($"{Rules}/{ruleId}");
        rule.GetProperty("kind").GetString().Should().Be("Pattern");
        rule.GetProperty("name").GetString().Should().Be("Employee numbers");
        rule.GetProperty("value").GetString().Should().Be(@"EMP-\d{5}");
        rule.GetProperty("enabled").GetBoolean().Should().BeTrue();
        try
        {
            // PRV-06: a guide recorded now has the employee number masked wherever its steps' words show it.
            using var ed = await app.BearerAsync(GuideFixture.Ed);
            var recording = await RecordGuideAsync(app.Factory, ed, Navigate(1, title: "Profile of EMP-12345"), Input(2, "Employee number", "#employee", "emp-12345"));
            recording.Status.Should().Be("Complete");
            var steps = await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().Where(s => s.GuideId == recording.GuideId && s.Kind == StepKind.Step).OrderBy(s => s.SortOrder).ToListAsync(Ct));
            steps.Should().HaveCount(2);
            steps[0].PageTitle.Should().Be("Profile of " + SensitiveText.Mask);
            steps[1].TypedValue.Should().Be(SensitiveText.Mask);
            steps.Should().AllSatisfy(s => s.InstructionText.Should().NotContainEquivalentOf("EMP-12345"));

            // Turned off, it masks nothing.
            var off = await Ada.SendJsonAsync(HttpMethod.Patch, $"{Rules}/{ruleId}", new { enabled = false });
            off.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonAsync(off)).GetProperty("enabled").GetBoolean().Should().BeFalse();
            (await RedactionAsync()).Mask("Badge EMP-12345").Should().Be("Badge EMP-12345");

            // ADM-04: audited with its name and kind, never its pattern.
            var events = (await EventsSinceAsync("redaction_rule.created", since)).Concat(await EventsSinceAsync("redaction_rule.changed", since)).ToList();
            events.Should().HaveCount(2).And.AllSatisfy(e => e.Should().Contain(ruleId.ToString()).And.Contain("Employee numbers").And.Contain("\"kind\":\"Pattern\"").And.NotContain("EMP-"));
            events.Should().ContainSingle(e => e.Contains("\"fields\":\"enabled\"", StringComparison.Ordinal) && e.Contains("\"enabled\":\"off\"", StringComparison.Ordinal));
        }
        finally
        {
            await DeleteRuleAsync(ruleId);
        }

        (await EventsSinceAsync("redaction_rule.deleted", since)).Should().ContainSingle().Which.Should().Contain("Employee numbers").And.NotContain("EMP-");
    }

    [Fact]
    public async Task What_cannot_be_used_is_refused_with_the_reason()
    {
        var before = await RuleCountAsync();
        var broken = await Ada.SendJsonAsync(HttpMethod.Post, Rules, new { kind = "Pattern", name = "Broken", value = @"(EMP-\d{5}" });
        broken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await JsonAsync(broken);
        problem.GetProperty("errors").GetProperty("value")[0].GetString().Should().Be("A ( has no closing ). The problem is near character 10.");
        problem.GetProperty("title").GetString().Should().Be("A ( has no closing ). The problem is near character 10.");

        (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Post, Rules, new { kind = "CssSelector", name = "Hidden", value = ".secret { display: none }" })))
            .Should().ContainKey("value").WhoseValue.Should().Equal("A CSS selector cannot contain { } < >.");
        (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Post, Rules, new { kind = "Regex", name = "Odd", value = "x" }))).Should().ContainKey("kind");
        (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Post, Rules, new { kind = "WindowName" }))).Keys.Should().BeEquivalentTo("name", "value");
        (await RuleCountAsync()).Should().Be(before);

        // A change to a rule is checked the same way, and changes nothing when refused.
        var rule = await CreateRuleAsync("Pattern", "Order numbers", @"ORD-\d{6}");
        try
        {
            (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Patch, $"{Rules}/{rule}", new { value = "a**" }))).Should().ContainKey("value");
            (await JsonAsync(await Ada.SendJsonAsync(HttpMethod.Get, $"{Rules}/{rule}", antiforgery: false))).GetProperty("value").GetString().Should().Be(@"ORD-\d{6}");

            // On the page, the reason is shown by the field, with what was typed kept.
            await Ada.OpenAsync(Page);
            var refused = await Ada.SubmitAndFollowAsync("#add-rule", new Dictionary<string, string?> { ["NewRule.Kind"] = "Pattern", ["NewRule.Name"] = "Broken", ["NewRule.Value"] = "(EMP" });
            refused.QuerySelector("#new-rule-value-error")!.TextContent.Should().Be("A ( has no closing ). The problem is near character 4.");
            ((IHtmlInputElement)refused.QuerySelector("#new-rule-value")!).Value.Should().Be("(EMP");
            ((IHtmlInputElement)refused.QuerySelector("#new-rule-name")!).Value.Should().Be("Broken");

            await Ada.OpenAsync(Page);
            var edit = await Ada.SubmitAndFollowAsync($"form[action*='handler=UpdateRule'][action*='{rule}']", new Dictionary<string, string?> { ["value"] = "[0-9" });
            var item = edit.QuerySelector($"[data-rule-id='{rule}']")!;
            item.QuerySelector("details")!.HasAttribute("open").Should().BeTrue();
            item.QuerySelector(".invalid-feedback")!.TextContent.Should().Be("A [ has no closing ]. The problem is near character 4.");
            (await RuleCountAsync()).Should().Be(before + 1);
        }
        finally
        {
            await DeleteRuleAsync(rule);
        }

        // Settings outside what is allowed.
        (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { reviewDays = 0 }))).Should().ContainKey("reviewDays");
        (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { reviewDays = Core.Workspaces.Workspace.MaxRedactionReviewDays + 1 }))).Should().ContainKey("reviewDays");
        (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { originalsPolicy = "DeleteEverything" }))).Should().ContainKey("originalsPolicy");
        (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { nationalIdFormats = new[] { "us-ssn", "fr-insee" } })))
            .Should().ContainKey("nationalIdFormats").WhoseValue.Should().Equal("Nabu does not know the national ID format “fr-insee”.");
        (await RedactionAsync()).ReviewDays.Should().Be(Core.Workspaces.Workspace.DefaultRedactionReviewDays);
    }

    [Fact]
    public async Task Keeping_no_original_deletes_those_kept_once_confirmed_starts_older_reviews_and_is_audited()
    {
        await SetPolicyAsync(OriginalsPolicy.KeepForAdmins);
        var flattened = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Original kept", uniqueImage: true);
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{flattened.Id}/redactions/finish")).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();
        (await StepAsync(flattened.ImageStepId)).OriginalBlobKey.Should().Be(flattened.ImageKey);
        var older = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Blurred, never reviewed", uniqueImage: true);
        (await StepAsync(older.ImageStepId)).FlattenDueUtc.Should().BeNull();
        var kept = await GuideData.QueryAsync(app.Factory, db => db.Steps.IgnoreQueryFilters().CountAsync(s => s.OriginalBlobKey != null, Ct));
        kept.Should().BePositive();
        var since = DateTime.UtcNow;
        try
        {
            // The page says how many originals would go, and that it cannot be undone.
            var page = await Ada.OpenAsync(Page);
            (await JsonAsync(await Ada.SendJsonAsync(HttpMethod.Get, Settings, antiforgery: false))).GetProperty("originalsKept").GetInt32().Should().Be(kept);
            page.QuerySelector("label[for='delete-originals']")!.TextContent.Trim().Should().Be(kept == 1
                ? "Delete the 1 original kept now. This cannot be undone."
                : $"Delete the {kept} originals kept now. This cannot be undone.");

            // Without the confirmation, on the page or through the API, nothing changes.
            var unconfirmed = await Ada.SubmitAndFollowAsync("#originals-form", new Dictionary<string, string?> { ["Originals.OriginalsPolicy"] = "KeepNone" });
            unconfirmed.QuerySelector("#delete-originals-error")!.TextContent.Should().Contain("cannot be undone. Confirm it to go on.");
            unconfirmed.QuerySelector("#delete-originals-confirm")!.HasAttribute("hidden").Should().BeFalse();
            ((IHtmlInputElement)unconfirmed.QuerySelector("#originals-keep-none")!).IsChecked.Should().BeTrue("the choice is kept");
            var refused = await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { originalsPolicy = "KeepNone" });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ErrorsAsync(refused)).Should().ContainKey("deleteOriginals");
            (await RedactionAsync()).Originals.Should().Be(OriginalsPolicy.KeepForAdmins);
            (await StepAsync(flattened.ImageStepId)).OriginalBlobKey.Should().NotBeNull();

            // Confirmed: the kept originals go at once, in the same transaction as the change.
            await Ada.OpenAsync(Page);
            var confirmed = await Ada.SubmitAsync("#originals-form", new Dictionary<string, string?>
            {
                ["Originals.OriginalsPolicy"] = "KeepNone",
                ["Originals.DeleteOriginals"] = "true",
                ["Originals.ReviewDays"] = "3",
            });
            TestBrowser.Location(confirmed).Should().Be(Page + "#originals");
            (await Ada.OpenAsync(Page)).QuerySelector(".alert-success")!.TextContent.Should().Contain(kept == 1 ? "1 original was deleted." : $"{kept} originals were deleted.");
            (await RedactionAsync()).Should().Match<WorkspaceRedaction>(r => r.Originals == OriginalsPolicy.KeepNone && r.ReviewDays == 3);
            (await StepAsync(flattened.ImageStepId)).OriginalBlobKey.Should().BeNull();
            (await GuideData.QueryAsync(app.Factory, db => db.Steps.IgnoreQueryFilters().CountAsync(s => s.OriginalBlobKey != null, Ct))).Should().Be(0);

            // Screenshots blurred before reviews ended by themselves start theirs, with the new review time.
            await app.Factory.RunJobsAsync();
            (await StepAsync(older.ImageStepId)).FlattenDueUtc.Should().BeCloseTo(DateTime.UtcNow.AddDays(3), TimeSpan.FromMinutes(5));

            // ADM-04: audited with the policy before and after, and how many originals went.
            var audited = (await EventsSinceAsync("workspace.redaction_settings_changed", since)).Should().ContainSingle().Subject;
            var changed = JsonDocument.Parse(audited).RootElement;
            changed.GetProperty("previousOriginalsPolicy").GetString().Should().Be("KeepForAdmins");
            changed.GetProperty("originalsPolicy").GetString().Should().Be("KeepNone");
            changed.GetProperty("previousReviewDays").GetInt32().Should().Be(Core.Workspaces.Workspace.DefaultRedactionReviewDays);
            changed.GetProperty("reviewDays").GetInt32().Should().Be(3);
            changed.GetProperty("auditDetails").GetProperty("originalsDeleted").GetString().Should().Be(kept.ToString(System.Globalization.CultureInfo.InvariantCulture));

            // With none kept, nothing is asked any more.
            (await Ada.OpenAsync(Page)).QuerySelector("#delete-originals").Should().BeNull();
        }
        finally
        {
            (await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { originalsPolicy = "KeepForAdmins", reviewDays = Core.Workspaces.Workspace.DefaultRedactionReviewDays }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task The_tester_shows_what_would_be_masked_and_a_pattern_that_never_finishes_runs_out_of_time_safely()
    {
        var rule = await CreateRuleAsync("Pattern", "Order numbers", @"ORD-\d{6}");
        try
        {
            const string sample = "Order ORD-123456 for anna@example.com, <b>today</b>";
            var tested = await JsonAsync(await Ada.SendJsonAsync(HttpMethod.Post, Tester, new { sample }));
            tested.GetProperty("matches").GetInt32().Should().Be(2);
            tested.GetProperty("redactionOff").GetBoolean().Should().BeFalse();
            tested.GetProperty("masked").GetString().Should().Be("Order •••••• for ••••••, <b>today</b>");
            var segments = tested.GetProperty("segments").EnumerateArray().ToList();
            string.Concat(segments.Select(s => s.GetProperty("text").GetString())).Should().Be(sample);
            var found = segments.Where(s => s.GetProperty("kind").ValueKind != JsonValueKind.Null)
                .Select(s => (s.GetProperty("text").GetString(), s.GetProperty("kind").GetString(), s.GetProperty("label").GetString()));
            found.Should().Equal(("ORD-123456", "Custom", "Rule “Order numbers”"), ("anna@example.com", "Email", "Email address"));
            tested.GetProperty("timedOut").EnumerateArray().Should().BeEmpty();

            // A pattern on its own, before it is added.
            var tried = await JsonAsync(await Ada.SendJsonAsync(HttpMethod.Post, Tester, new { sample, pattern = "today" }));
            tried.GetProperty("matches").GetInt32().Should().Be(1);
            tried.GetProperty("segments").EnumerateArray().Single(s => s.GetProperty("kind").ValueKind != JsonValueKind.Null).GetProperty("label").GetString()
                .Should().Be("The pattern being tried");

            // A pattern that backtracks for ever runs out of time, finds nothing, says so, and the answer comes quickly.
            var timer = Stopwatch.StartNew();
            var slow = await Ada.SendJsonAsync(HttpMethod.Post, Tester, new { sample = new string('a', 40) + "!", pattern = "(a+)+$" });
            timer.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
            slow.StatusCode.Should().Be(HttpStatusCode.OK);
            var timedOut = await JsonAsync(slow);
            timedOut.GetProperty("matches").GetInt32().Should().Be(0);
            timedOut.GetProperty("timedOut").EnumerateArray().Should().ContainSingle().Which.GetProperty("label").GetString().Should().Be("The pattern being tried");

            (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Post, Tester, new { sample, pattern = "(oops" }))).Should().ContainKey("pattern");
            (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Post, Tester, new { sample = " " }))).Should().ContainKey("sample");
            (await ErrorsAsync(await Ada.SendJsonAsync(HttpMethod.Post, Tester, new { sample = new string('x', RedactionSettingsService.MaxSampleLength + 1) }))).Should().ContainKey("sample");

            // Without the script, the page shows the result, every piece of the sample as text and never as markup.
            await Ada.OpenAsync(Page);
            var page = await Ada.SubmitAndFollowAsync("#tester-form", new Dictionary<string, string?> { ["Tester.Sample"] = "<script>alert(1)</script> anna@example.com <img src=x onerror=alert(2)>" });
            var highlighted = page.QuerySelector("#tester-highlighted")!;
            highlighted.QuerySelectorAll("script, img").Should().BeEmpty();
            highlighted.TextContent.Should().StartWith("<script>alert(1)</script> anna@example.com");
            highlighted.QuerySelector("mark")!.TextContent.Should().Be("anna@example.com");
            highlighted.QuerySelector("mark")!.GetAttribute("title").Should().Be("Email address");
            page.QuerySelector("#tester-summary")!.TextContent.Trim().Should().Be("1 match would be masked.");
            page.QuerySelector("#tester-masked")!.TextContent.Should().Be("<script>alert(1)</script> •••••• <img src=x onerror=alert(2)>");

            await Ada.OpenAsync(Page);
            var slowPage = await Ada.SubmitAndFollowAsync("#tester-form", new Dictionary<string, string?> { ["Tester.Sample"] = new string('a', 40) + "!", ["Tester.Pattern"] = "(a+)+$" });
            slowPage.QuerySelector(".tester-timeout")!.TextContent.Should().StartWith("The pattern being tried ran out of time on this text");
        }
        finally
        {
            await DeleteRuleAsync(rule);
        }
    }

    [Fact]
    public async Task Admins_manage_rules_on_the_page_up_to_a_hundred()
    {
        await Ada.OpenAsync(Page);
        var added = await Ada.SubmitAsync("#add-rule", new Dictionary<string, string?> { ["NewRule.Kind"] = "CssSelector", ["NewRule.Name"] = "Account numbers", ["NewRule.Value"] = "  #account-number  " });
        TestBrowser.Location(added).Should().Be(Page + "#rules");
        var rule = await GuideData.QueryAsync(app.Factory, db => db.RedactionRules.AsNoTracking().SingleAsync(r => r.Name == "Account numbers", Ct));
        (rule.Kind, rule.Value, rule.Enabled).Should().Be((RedactionRuleKind.CssSelector, "#account-number", true));
        try
        {
            var page = await Ada.OpenAsync(Page);
            Ada.Messages().Should().Contain("Rule added.");
            var item = page.QuerySelector($"[data-rule-id='{rule.Id}']")!;
            item.TextContent.Should().Contain("Account numbers").And.Contain("CSS selector").And.Contain("#account-number");

            // Turned off and on again, renamed, and refused a value a selector cannot have.
            await Ada.SubmitAsync($"form[action*='handler=EnableRule'][action*='{rule.Id}']");
            (await RuleAsync(rule.Id)).Enabled.Should().BeFalse();
            (await Ada.OpenAsync(Page)).QuerySelector($"[data-rule-id='{rule.Id}']")!.TextContent.Should().Contain("Off");
            await Ada.SubmitAsync($"form[action*='handler=EnableRule'][action*='{rule.Id}']");
            (await RuleAsync(rule.Id)).Enabled.Should().BeTrue();

            await Ada.OpenAsync(Page);
            await Ada.SubmitAsync($"form[action*='handler=UpdateRule'][action*='{rule.Id}']", new Dictionary<string, string?> { ["name"] = "Account fields", ["value"] = ".account input" });
            (await RuleAsync(rule.Id)).Should().Match<RedactionRule>(r => r.Name == "Account fields" && r.Value == ".account input");
            await Ada.OpenAsync(Page);
            (await Ada.SubmitAsync($"form[action*='handler=UpdateRule'][action*='{rule.Id}']", new Dictionary<string, string?> { ["value"] = "div > input" })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await RuleAsync(rule.Id)).Value.Should().Be(".account input");

            // A workspace has a hundred rules at most; the page says so instead of offering to add one.
            var workspaceId = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
            var room = RedactionRule.MaxPerWorkspace - await RuleCountAsync();
            await GuideData.ExecuteAsync(app.Factory, db =>
            {
                db.RedactionRules.AddRange(Enumerable.Range(0, room).Select(i => new RedactionRule
                {
                    WorkspaceId = workspaceId,
                    Kind = RedactionRuleKind.WindowName,
                    Name = $"Filler {i}",
                    Value = $"Window {i}",
                    CreatedUtc = DateTime.UtcNow,
                    UpdatedUtc = DateTime.UtcNow,
                }));
                return Task.CompletedTask;
            });
            try
            {
                var full = await Ada.OpenAsync(Page);
                full.QuerySelector("#rules-full")!.TextContent.Should().Be("This workspace has 100 rules, the most it can have. Delete one to add another.");
                full.QuerySelector("#add-rule").Should().BeNull();
                var refused = await Ada.SendJsonAsync(HttpMethod.Post, Rules, new { kind = "Pattern", name = "One too many", value = "x" });
                refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await ErrorsAsync(refused)).Should().ContainKey(string.Empty).WhoseValue.Should().Equal("This workspace has 100 rules, the most it can have. Delete one to add another.");
                (await RuleCountAsync()).Should().Be(RedactionRule.MaxPerWorkspace);
            }
            finally
            {
                await GuideData.ExecuteAsync(app.Factory, db => db.RedactionRules.Where(r => r.Name.StartsWith("Filler ")).ExecuteDeleteAsync(Ct));
            }

            // Deleted from the page (after the confirmation scripts ask for).
            var form = (await Ada.OpenAsync(Page)).QuerySelector($"form[action*='handler=DeleteRule'][action*='{rule.Id}']")!;
            form.GetAttribute("data-confirm").Should().Be("Delete the rule “Account fields”? What it found in guides already made stays blurred.");
            TestBrowser.Location(await Ada.SubmitAsync((IHtmlFormElement)form)).Should().Be(Page + "#rules");
            (await GuideData.QueryAsync(app.Factory, db => db.RedactionRules.AnyAsync(r => r.Id == rule.Id, Ct))).Should().BeFalse();
        }
        finally
        {
            await GuideData.ExecuteAsync(app.Factory, db => db.RedactionRules.Where(r => r.Id == rule.Id).ExecuteDeleteAsync(Ct));
        }
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    /// <summary>The field errors of a Problem Details answer (400).</summary>
    private static async Task<Dictionary<string, string[]>> ErrorsAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
        return (await JsonAsync(response)).GetProperty("errors").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    private async Task<Guid> CreateRuleAsync(string kind, string name, string value)
    {
        var created = await Ada.SendJsonAsync(HttpMethod.Post, Rules, new { kind, name, value });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        return (await JsonAsync(created)).GetProperty("id").GetGuid();
    }

    private async Task DeleteRuleAsync(Guid ruleId) =>
        (await Ada.SendJsonAsync(HttpMethod.Delete, $"{Rules}/{ruleId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

    private Task<RedactionRule> RuleAsync(Guid ruleId) =>
        GuideData.QueryAsync(app.Factory, db => db.RedactionRules.AsNoTracking().SingleAsync(r => r.Id == ruleId, Ct));

    private Task<int> RuleCountAsync() => GuideData.QueryAsync(app.Factory, db => db.RedactionRules.CountAsync(Ct));

    /// <summary>What new guides of Acme are checked with, as the pipeline reads it.</summary>
    private async Task<WorkspaceRedaction> RedactionAsync()
    {
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        await using var scope = app.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RedactionService>().ForWorkspaceAsync(acme, Ct);
    }

    private Task<List<string>> EventsSinceAsync(string type, DateTime since) =>
        GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AsNoTracking()
            .Where(m => m.Type == type && m.OccurredUtc >= since)
            .OrderBy(m => m.OccurredUtc)
            .Select(m => m.PayloadJson)
            .ToListAsync(Ct));

    private Task SetPolicyAsync(OriginalsPolicy policy) =>
        GuideData.ExecuteAsync(app.Factory, db => db.Workspaces.Where(w => w.Name == GuideFixture.Acme).ExecuteUpdateAsync(set => set.SetProperty(w => w.OriginalsPolicy, policy), Ct));

    private Task<Step> StepAsync(Guid stepId) =>
        GuideData.QueryAsync(app.Factory, db => db.Steps.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == stepId, Ct));
}

/// <summary>PRV-10: a server that does not read screenshots says so on the redaction page, and what to install.</summary>
public sealed class RedactionWithoutOcrTests(SqlServerFixture sql)
{
    [Fact]
    public async Task The_page_says_when_screenshots_are_not_read_on_this_server()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        factory.Settings["Redaction:Ocr:Enabled"] = "false";
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);

        var page = await owner.OpenAsync("/w/acme/redaction");

        page.QuerySelector("#ocr-status")!.TextContent.Trim().Should().Be("Screenshots are not read on this server, so only step text is masked. Install Tesseract (see docs/install.md).");
        var settings = await (await owner.SendJsonAsync(HttpMethod.Get, "/api/v1/workspace/redaction", antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        settings.GetProperty("ocrAvailable").GetBoolean().Should().BeFalse();
        settings.GetProperty("originalsPolicy").GetString().Should().Be("KeepForAdmins", "keeping originals for owners and admins is the default (Q2)");
        settings.GetProperty("knownNationalIdFormats").EnumerateArray().Select(f => f.GetProperty("name").GetString()).Should().Equal(NationalIds.Formats.Select(f => f.Name));
    }
}
