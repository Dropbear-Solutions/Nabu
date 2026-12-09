using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Events;
using Nabu.Core.Privacy;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Recordings;

/// <summary>
/// PRV-04, PRV-05 and CAP-16 (ADR 0046, ADR 0047): the workspace's recording policy, which the browser extension reads
/// before it records: strict mode (an Owner or Admin requires it on the Redaction page), the detectors and patterns
/// strict mode uses, the CSS selectors always blurred, window and control names, and the blocked and allowed sites, which are rules
/// of their own kinds. Only enabled rules are in it, only the current workspace's, and only for those who can record.
/// </summary>
public sealed class RecordingPolicyTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private const string Policy = "/api/v1/recordings/policy";
    private const string Settings = "/api/v1/workspace/redaction";
    private const string Rules = Settings + "/rules";
    private const string Page = "/w/acme/redaction";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestBrowser Ada => app.Browser(GuideFixture.Ada);

    [Fact]
    public async Task An_editor_reads_strict_mode_the_detectors_and_the_enabled_rules_of_the_current_workspace()
    {
        var created = new List<Guid>
        {
            await CreateRuleAsync("CssSelector", "Account numbers", "#account-number"),
            await CreateRuleAsync("CssSelector", "Old form", ".old-form", enabled: false),
            await CreateRuleAsync("Pattern", "Employee numbers", @"EMP-\d{5}"),
            await CreateRuleAsync("WindowName", "Payroll", "Payroll – Employees"),
            await CreateRuleAsync("ControlName", "Salary field", " SalaryBox "),
            await CreateRuleAsync("BlockedSite", "Our bank", " https://*.Bank.Example/login "),
            await CreateRuleAsync("AllowedSite", "Intranet", "intranet.example"),
        };
        try
        {
            (await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { strictMode = true, phones = false })).StatusCode.Should().Be(HttpStatusCode.OK);

            using var ed = await app.BearerAsync(GuideFixture.Ed);
            var response = await ed.GetAsync(new Uri(Policy, UriKind.Relative), Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var policy = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

            policy.GetProperty("strictMode").GetBoolean().Should().BeTrue();
            var detectors = policy.GetProperty("detectors");
            detectors.GetProperty("automaticRedaction").GetBoolean().Should().BeTrue();
            detectors.GetProperty("emails").GetBoolean().Should().BeTrue();
            detectors.GetProperty("phones").GetBoolean().Should().BeFalse();
            detectors.GetProperty("nationalIdFormats").EnumerateArray().Select(f => f.GetString()).Should().Equal(NationalIds.DefaultFormats);
            detectors.GetProperty("patterns").EnumerateArray().Select(p => (p.GetProperty("id").GetGuid(), p.GetProperty("pattern").GetString()))
                .Should().Equal((created[2], @"EMP-\d{5}"));
            policy.GetProperty("selectors").EnumerateArray().Select(s => s.GetString()).Should().Equal(["#account-number"], "a rule turned off is left out");
            policy.GetProperty("windowNames").EnumerateArray().Select(s => s.GetString()).Should().Equal("Payroll – Employees");
            policy.GetProperty("controlNames").EnumerateArray().Select(s => s.GetString()).Should().Equal(["SalaryBox"], "the desktop recorder blurs these controls (DSK-07)");
            policy.GetProperty("sites").GetProperty("blocked").EnumerateArray().Select(s => s.GetString()).Should().Equal(["*.bank.example"], "sites are stored as the extension matches them");
            policy.GetProperty("sites").GetProperty("allowed").EnumerateArray().Select(s => s.GetString()).Should().Equal("intranet.example");

            // Another workspace's owner, who has no rules, reads her own workspace's policy.
            var mallory = app.Browser(GuideFixture.Mallory);
            var theirs = await (await mallory.SendJsonAsync(HttpMethod.Get, Policy, antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            theirs.GetProperty("strictMode").GetBoolean().Should().BeFalse();
            theirs.GetProperty("selectors").EnumerateArray().Should().BeEmpty();
            theirs.GetProperty("sites").GetProperty("blocked").EnumerateArray().Should().BeEmpty();
            var acme = new Dictionary<string, string> { ["X-Nabu-Workspace"] = (await app.Factory.WorkspaceIdAsync(GuideFixture.Acme)).ToString() };
            (await mallory.SendJsonAsync(HttpMethod.Get, Policy, antiforgery: false, headers: acme)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            (await Ada.SendJsonAsync(HttpMethod.Put, Settings, new { strictMode = false, phones = true })).StatusCode.Should().Be(HttpStatusCode.OK);
            foreach (var rule in created)
            {
                (await Ada.SendJsonAsync(HttpMethod.Delete, $"{Rules}/{rule}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
            }
        }
    }

    [Fact]
    public async Task Only_those_who_can_record_read_the_policy_and_tokens_need_the_recording_scope()
    {
        (await app.Browser(GuideFixture.Vic).SendJsonAsync(HttpMethod.Get, Policy, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "viewers cannot record");
        (await app.Browser(GuideFixture.Nia).SendJsonAsync(HttpMethod.Get, Policy, antiforgery: false)).StatusCode.Should().Be(HttpStatusCode.OK);

        var recorder = await app.Browser(GuideFixture.Ed).CreateTokenAsync("Recorder", ["recordings:write"]);
        var reader = await app.Browser(GuideFixture.Ed).CreateTokenAsync("Reader", ["guides:read"]);
        (await app.Factory.ApiGetAsync(recorder, Policy)).StatusCode.Should().Be(HttpStatusCode.OK);
        var refused = await app.Factory.ApiGetAsync(reader, Policy);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refused.Headers.WwwAuthenticate.ToString().Should().Contain("recordings:write");
    }

    [Fact]
    public async Task An_admin_requires_strict_mode_on_the_page_and_the_change_is_audited()
    {
        var page = await Ada.OpenAsync(Page);
        page.QuerySelector("#strict-mode")!.HasAttribute("checked").Should().BeFalse("strict mode is off by default");
        page.QuerySelector("#recording")!.TextContent.Should().Contain("Require strict mode");

        var since = DateTime.UtcNow;
        var saved = await Ada.SubmitAsync("#recording-form", new Dictionary<string, string?> { ["Recording.StrictMode"] = "true" });
        TestBrowser.Location(saved).Should().Be(Page + "#recording");
        try
        {
            (await Ada.OpenAsync(Page)).QuerySelector("#strict-mode")!.HasAttribute("checked").Should().BeTrue();
            var settings = await (await Ada.SendJsonAsync(HttpMethod.Get, Settings, antiforgery: false)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            settings.GetProperty("strictMode").GetBoolean().Should().BeTrue();

            // ADM-04: audited as a change of the redaction settings.
            var audited = await GuideData.QueryAsync(app.Factory, db => db.OutboxMessages.AsNoTracking()
                .Where(m => m.Type == "workspace.redaction_settings_changed" && m.OccurredUtc >= since)
                .Select(m => m.PayloadJson)
                .ToListAsync(Ct));
            var details = JsonDocument.Parse(audited.Should().ContainSingle().Subject).RootElement.GetProperty("auditDetails");
            details.GetProperty("strictMode").GetString().Should().Be(RedactionSettingsChanged.On);
        }
        finally
        {
            // An unticked box is not sent: saving the form without it turns strict mode off again.
            await Ada.OpenAsync(Page);
            await Ada.SubmitAsync("#recording-form", new Dictionary<string, string?> { ["Recording.StrictMode"] = null });
            (await Ada.OpenAsync(Page)).QuerySelector("#strict-mode")!.HasAttribute("checked").Should().BeFalse();
        }
    }

    [Fact]
    public async Task Blocked_and_allowed_sites_are_rules_checked_as_sites()
    {
        var refused = await Ada.SendJsonAsync(HttpMethod.Post, Rules, new { kind = "BlockedSite", name = "Everything", value = "*" });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("value")[0].GetString()
            .Should().Be("Enter a site such as bank.example, or *.bank.example for it and every site under it.");

        await Ada.OpenAsync(Page);
        await Ada.SubmitAsync("#add-rule", new Dictionary<string, string?> { ["NewRule.Kind"] = "AllowedSite", ["NewRule.Name"] = "Payroll", ["NewRule.Value"] = "Payroll.Example" });
        var rule = await GuideData.QueryAsync(app.Factory, db => db.RedactionRules.AsNoTracking().SingleAsync(r => r.Name == "Payroll", Ct));
        try
        {
            (rule.Kind, rule.Value).Should().Be((RedactionRuleKind.AllowedSite, "payroll.example"));
            var item = (await Ada.OpenAsync(Page)).QuerySelector($"[data-rule-id='{rule.Id}']")!;
            item.TextContent.Should().Contain("Allowed site").And.Contain("payroll.example");
        }
        finally
        {
            (await Ada.SendJsonAsync(HttpMethod.Delete, $"{Rules}/{rule.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task The_server_says_it_has_the_policy_and_who_i_am_says_my_colour_mode()
    {
        using var anonymous = new TestBrowser(app.Factory);
        var info = await anonymous.Client.GetFromJsonAsync<JsonElement>(new Uri("/api/v1/server-info", UriKind.Relative), Ct);
        info.GetProperty("apiMinorVersion").GetInt32().Should().BeGreaterThanOrEqualTo(2, "2 adds the recording policy and the colour mode; later additions count on from it");

        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var me = await ed.GetFromJsonAsync<JsonElement>(new Uri("/api/v1/me", UriKind.Relative), Ct);
        me.GetProperty("colourMode").GetString().Should().BeOneOf("System", "Light", "Dark");
    }

    private async Task<Guid> CreateRuleAsync(string kind, string name, string value, bool enabled = true)
    {
        var created = await Ada.SendJsonAsync(HttpMethod.Post, Rules, new { kind, name, value, enabled });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }
}
