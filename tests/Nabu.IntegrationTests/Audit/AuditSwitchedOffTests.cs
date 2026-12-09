using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Events;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Audit;

/// <summary>ADM-04 (ADR 0023): with <c>Audit:Enabled</c> false, for a testing environment, the server runs without an audit database.</summary>
public sealed class AuditSwitchedOffTests(SqlServerFixture sql)
{
    private const string Owner = "owner@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Without_an_audit_database_the_server_starts_is_ready_and_audits_nothing()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        factory.Settings["Audit:Enabled"] = "false";
        factory.Settings["ConnectionStrings:Audit"] = string.Empty;
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        factory.Logs.AllText.Should().Contain("The audit log is switched off");

        // An audited action reaches every subscriber, the audit log's included, and none of them fails.
        var guide = await factory.CreateGuideAsync(Owner, "Not audited");
        (await owner.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await factory.RunJobsAsync();
        (await factory.JobsAsync(DispatchOutboxMessage.JobType)).Should().NotBeEmpty().And.OnlyContain(j => j.Status == JobStatus.Succeeded);

        (await owner.OpenAsync("/w/acme/audit")).QuerySelector("#audit-empty").Should().NotBeNull();
        (await owner.GetAsync("/w/acme/dashboard")).StatusCode.Should().Be(HttpStatusCode.OK);
        using var client = factory.CreateClient();
        (await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var scope = factory.Services.CreateAsyncScope();
        using var export = new MemoryStream();
        await scope.ServiceProvider.GetRequiredService<PersonalDataService>().ExportAsync(await factory.UserIdAsync(Owner), export, Ct);
        using var json = JsonDocument.Parse(export.ToArray());
        json.RootElement.GetProperty("auditEntries").GetArrayLength().Should().Be(0);
    }
}
