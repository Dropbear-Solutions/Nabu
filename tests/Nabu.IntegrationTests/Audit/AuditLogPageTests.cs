using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Audit;

/// <summary>
/// ADM-04 (ADR 0044): a workspace's audit log, read by its Owners and Admins on a page, as CSV and through the API
/// (scope <c>audit:read</c>). It shows what happened in the workspace and its members' sign-ins, never another
/// workspace's events; a downloaded log cannot run formulas, and each download is in the log.
/// </summary>
public sealed class AuditLogPageTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Owners_and_admins_read_what_happened_in_their_workspace_and_nothing_else()
    {
        var acmeGuide = await app.Factory.CreateGuideAsync(GuideFixture.Olive, "Quarterly close");
        var globexGuide = await app.Factory.CreateGuideAsync(GuideFixture.Mallory, "Globex secret plan");
        (await app.Browser(GuideFixture.Olive).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{acmeGuide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await app.Browser(GuideFixture.Mallory).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{globexGuide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();

        foreach (var admin in new[] { GuideFixture.Olive, GuideFixture.Ada })
        {
            var page = await app.Browser(admin).OpenAsync("/w/acme/audit");
            var rows = page.QuerySelectorAll("#audit-log tbody tr");
            var deleted = rows.Should().ContainSingle(r => r.GetAttribute("data-action") == "guide.deleted" && r.TextContent.Contains("Quarterly close")).Subject;
            deleted.TextContent.Should().Contain("Guide moved to the trash").And.Contain("Olive");
            rows.Should().Contain(r => r.GetAttribute("data-action") == "user.signed_in" && r.TextContent.Contains(GuideFixture.Ed), "the sign-ins of the workspace's members are in its log");
            page.Body!.TextContent.Should().NotContain("Globex secret plan").And.NotContain("mallory");
        }

        TestBrowser.Location(await app.Browser(GuideFixture.Ed).GetAsync("/w/acme/audit")).Should().StartWith("/Account/AccessDenied", "only Owners and Admins read the log");
        (await app.Browser(GuideFixture.Olive).OpenAsync("/w/acme")).QuerySelector("#admin-menu a.dropdown-item[href='/w/acme/audit']").Should().NotBeNull();
        (await app.Browser(GuideFixture.Ed).OpenAsync("/w/acme")).QuerySelector("a[href='/w/acme/audit']").Should().BeNull();
    }

    [Fact]
    public async Task The_log_is_filtered_by_kind_person_and_dates()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Ada, "Filtered guide");
        (await app.Browser(GuideFixture.Ada).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();
        var olive = app.Browser(GuideFixture.Olive);
        var ada = await app.Factory.UserIdAsync(GuideFixture.Ada);

        var account = await olive.OpenAsync("/w/acme/audit?category=Account");
        account.QuerySelectorAll("#audit-log tbody tr").Should().NotBeEmpty().And.OnlyContain(
            r => r.GetAttribute("data-action")!.StartsWith("user.", StringComparison.Ordinal) || r.GetAttribute("data-action")!.StartsWith("token.", StringComparison.Ordinal),
            "account events are people's own: signing in and their tokens (another test of this class may have made one)");

        var adas = await olive.OpenAsync($"/w/acme/audit?person={ada}&category=Content");
        adas.QuerySelectorAll("#audit-log tbody tr").Should().ContainSingle().Which.TextContent.Should().Contain("Filtered guide");

        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2)).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        (await olive.OpenAsync($"/w/acme/audit?from={tomorrow}")).QuerySelector("#audit-empty").Should().NotBeNull();
        (await olive.OpenAsync($"/w/acme/audit?from={tomorrow}&to=2020-01-01")).QuerySelector(".alert-warning")!.TextContent.Should().Contain("The end date is before the start date.");
    }

    [Fact]
    public async Task The_log_is_filtered_by_one_action_on_the_page_in_the_download_and_through_the_API_ADM_04()
    {
        var gone = await app.Factory.CreateGuideAsync(GuideFixture.Olive, "Deleted for the action filter");
        (await app.Browser(GuideFixture.Olive).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{gone.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();
        var olive = app.Browser(GuideFixture.Olive);

        // The page offers every audited action, by kind, and shows only the one chosen.
        var page = await olive.OpenAsync("/w/acme/audit?action=guide.deleted");
        var select = page.QuerySelector("select#audit-action")!;
        select.QuerySelector("option[selected]")!.GetAttribute("value").Should().Be("guide.deleted");
        select.QuerySelectorAll("optgroup").Select(g => g.GetAttribute("label")).Should().Contain(["Sign-in and accounts", "Guides, folders and tags", "Settings and API keys"]);
        select.QuerySelectorAll("option").Select(o => o.GetAttribute("value")).Should().Contain(["", "guide.deleted", "page_template.saved", "api_key.created"]);
        var rows = page.QuerySelectorAll("#audit-log tbody tr");
        rows.Should().NotBeEmpty().And.OnlyContain(r => r.GetAttribute("data-action") == "guide.deleted");
        rows.Should().Contain(r => r.TextContent.Contains("Deleted for the action filter"));
        page.QuerySelector("#audit-csv")!.GetAttribute("href").Should().Contain("action=guide.deleted", "the download keeps the filter");

        // An action no event has, or one too long to be any, shows nothing rather than everything.
        (await olive.OpenAsync("/w/acme/audit?action=guide.nothing")).QuerySelector("#audit-empty").Should().NotBeNull();
        (await olive.OpenAsync($"/w/acme/audit?action={new string('x', 300)}")).QuerySelector("#audit-empty").Should().NotBeNull();

        // The download has only that action, and says in the log which action was downloaded.
        var csv = await (await olive.GetAsync("/w/acme/audit?handler=Csv&action=guide.deleted")).Content.ReadAsStringAsync(Ct);
        csv.Should().Contain("Deleted for the action filter").And.NotContain("Signed in", "members' sign-ins are other actions");
        await app.Factory.RunJobsAsync();
        (await app.Factory.EventsAsync("audit.exported")).Should().Contain(e => e.Contains("\"action\":\"guide.deleted\""));

        // The API takes the same filter.
        var reader = await olive.CreateTokenAsync("Action filter", ["audit:read"]);
        using var client = app.Factory.BearerClient(reader);
        var entries = (await client.GetFromJsonAsync<JsonElement>("/api/v1/audit?action=guide.deleted&pageSize=200", Ct)).GetProperty("entries").EnumerateArray().ToList();
        entries.Should().NotBeEmpty().And.OnlyContain(e => e.GetProperty("action").GetString() == "guide.deleted");
        var apiCsv = await client.GetStringAsync("/api/v1/audit/csv?action=guide.deleted", Ct);
        apiCsv.Should().Contain("Deleted for the action filter").And.NotContain("Signed in");
    }

    [Fact]
    public async Task The_downloaded_log_never_runs_a_formula_and_each_download_is_audited()
    {
        var guide = await app.Factory.CreateGuideAsync(GuideFixture.Olive, "=HYPERLINK(\"https://evil.example\",\"Click\")");
        (await app.Browser(GuideFixture.Olive).SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();

        var response = await app.Browser(GuideFixture.Olive).GetAsync("/w/acme/audit?handler=Csv&category=Content");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        response.Content.Headers.ContentDisposition!.FileName!.Trim('"').Should().StartWith("nabu-audit-acme-");
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        bytes.Take(3).Should().Equal([0xEF, 0xBB, 0xBF], "spreadsheets read the file as UTF-8");
        var csv = System.Text.Encoding.UTF8.GetString(bytes);
        csv.Should().StartWith("﻿\"Time (UTC)\",\"Action\"");
        csv.Should().Contain("\"'=HYPERLINK(\"\"https://evil.example\"\",\"\"Click\"\")\"", "a name that would be a formula starts with an apostrophe");

        await app.Factory.RunJobsAsync();
        (await app.Factory.EventsAsync("audit.exported")).Should().Contain(e => e.Contains("\"category\":\"Content\""));
    }

    [Fact]
    public async Task Security_tools_read_the_log_with_a_token_that_has_the_audit_scope()
    {
        var reader = await app.Browser(GuideFixture.Olive).CreateTokenAsync("SIEM", ["audit:read"]);
        var other = await app.Browser(GuideFixture.Olive).CreateTokenAsync("Guides only", ["guides:read"]);
        var editor = await app.Browser(GuideFixture.Ed).CreateTokenAsync("Ed's script", ["audit:read"]);

        using var client = app.Factory.BearerClient(reader);
        var first = await client.GetFromJsonAsync<JsonElement>("/api/v1/audit?pageSize=2", Ct);
        first.GetProperty("entries").GetArrayLength().Should().Be(2);
        var older = first.GetProperty("older").GetInt64();
        var second = await client.GetFromJsonAsync<JsonElement>($"/api/v1/audit?pageSize=2&before={older}", Ct);
        second.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).Should().OnlyContain(id => id < older, "pages continue where the last ended");
        (await client.GetAsync("/api/v1/audit/csv", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var wrongScope = app.Factory.BearerClient(other);
        (await wrongScope.GetAsync("/api/v1/audit", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var notAdmin = app.Factory.BearerClient(editor);
        (await notAdmin.GetAsync("/api/v1/audit", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
