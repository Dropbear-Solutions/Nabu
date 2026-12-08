using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Events;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Audit;

/// <summary>ADM-04, ADR 0023: the audit log is written from the outbox into its own database, which the app cannot change.</summary>
public sealed class AuditLogTests(OwnerFixture app, SqlServerFixture sql) : IClassFixture<OwnerFixture>
{
    private const string Owner = "owner@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The audit database, as the server's administrator (tests only).</summary>
    private string AdminAudit => new SqlConnectionStringBuilder(app.Factory.ConnectionString) { InitialCatalog = new SqlConnectionStringBuilder(app.Factory.AppConnectionStrings.Audit).InitialCatalog }.ConnectionString;

    [Fact]
    public async Task An_audited_change_is_recorded_once_with_its_personal_data_kept_apart()
    {
        var guide = await app.Factory.CreateGuideAsync(Owner, "Payroll run for Jane Doe");
        (await app.Owner.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();

        var entry = (await EntriesAsync(guide.Id)).Should().ContainSingle().Subject;
        entry.Action.Should().Be("guide.deleted");
        entry.ActorUserId.Should().Be(await app.Factory.UserIdAsync(Owner));
        entry.WorkspaceId.Should().Be(await app.Factory.WorkspaceIdAsync("Acme"));
        entry.TargetType.Should().Be("Guide");
        entry.Raw.Should().NotContain("Jane Doe", "names are personal data and stay out of the audit database");

        var personal = await GuideData.QueryAsync(app.Factory, db => db.AuditPersonalData.SingleAsync(p => p.OutboxMessageId == entry.OutboxMessageId, Token));
        personal.TargetName.Should().Be("Payroll run for Jane Doe");

        // A repeated delivery (after a crash, say) writes nothing new.
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            await db.OutboxMessages.Where(m => m.Id == entry.OutboxMessageId).ExecuteUpdateAsync(s => s.SetProperty(m => m.DispatchedUtc, (DateTime?)null), Token);
            db.Add(new Job { Type = DispatchOutboxMessage.JobType, PayloadJson = JsonSerializer.Serialize(new { messageId = entry.OutboxMessageId }), RunAfterUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow, MaxAttempts = 3 });
        });
        await app.Factory.RunJobsAsync();
        (await EntriesAsync(guide.Id)).Should().ContainSingle();
    }

    [Fact]
    public async Task Events_that_are_not_audited_stay_out_of_the_log()
    {
        var guide = await app.Factory.CreateGuideAsync(Owner, "Edited only");
        var current = await (await app.Owner.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{guide.Id}")).Content.ReadFromJsonAsync<JsonElement>(Token);
        var step = current.GetProperty("steps")[1];
        (await app.Owner.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{guide.Id}/steps/{step.GetProperty("id").GetGuid()}", new
        {
            rowVersion = step.GetProperty("rowVersion").GetString(),
            instructionHtml = "<p>Changed.</p>",
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        await app.Factory.RunJobsAsync();

        (await EntriesAsync(guide.Id)).Should().BeEmpty("a step's text changing is an edit, not an audited action");
    }

    [Fact]
    public async Task The_app_can_add_and_read_entries_but_never_change_or_remove_them()
    {
        var guide = await app.Factory.CreateGuideAsync(Owner, "Tamper test");
        (await app.Owner.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();
        var before = (await EntriesAsync(guide.Id)).Single();

        await using var connection = new SqlConnection(app.Factory.AppConnectionStrings.Audit);
        await connection.OpenAsync(Token);
        foreach (var statement in new[]
        {
            $"UPDATE [AuditEntries] SET [Action] = N'nothing.happened' WHERE [TargetId] = '{guide.Id}'",
            $"DELETE FROM [AuditEntries] WHERE [TargetId] = '{guide.Id}'",
            "TRUNCATE TABLE [AuditEntries]",
            "DISABLE TRIGGER [TR_AuditEntries_AppendOnly] ON [AuditEntries]",
            "ALTER TABLE [AuditEntries] DROP CONSTRAINT [PK_AuditEntries]",
            "DROP TABLE [AuditEntries]",
            "DELETE FROM [__EFMigrationsHistory]",
        })
        {
            await using var command = new SqlCommand(statement, connection);
            var act = () => command.ExecuteNonQueryAsync(Token);
            await act.Should().ThrowAsync<SqlException>($"the app's login must not be able to run: {statement}");
        }

        (await EntriesAsync(guide.Id)).Single().Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Even_an_administrator_cannot_edit_an_entry_without_removing_the_trigger_first()
    {
        var guide = await app.Factory.CreateGuideAsync(Owner, "Admin tamper test");
        (await app.Owner.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{guide.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.Factory.RunJobsAsync();

        await using var connection = new SqlConnection(AdminAudit);
        await connection.OpenAsync(Token);
        await using var command = new SqlCommand($"UPDATE [AuditEntries] SET [Action] = N'nothing.happened' WHERE [TargetId] = '{guide.Id}'", connection);
        var act = () => command.ExecuteNonQueryAsync(Token);
        (await act.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51000);
        (await EntriesAsync(guide.Id)).Single().Action.Should().Be("guide.deleted");
    }

    [Fact]
    public async Task The_server_refuses_to_start_with_an_audit_login_that_could_rewrite_the_log()
    {
        // The audit database is provisioned as usual, but the server is told to reach it as the administrator.
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        var admin = new SqlConnectionStringBuilder(factory.ConnectionString);
        factory.Settings["ConnectionStrings:Audit"] = new SqlConnectionStringBuilder(factory.ConnectionString) { InitialCatalog = admin.InitialCatalog + "_audit" }.ConnectionString;

        var start = () => factory.Server;

        start.Should().Throw<Exception>().Where(e => e.ToString().Contains("could change or delete audit entries", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Provisioning_is_repeatable_and_refuses_an_administrator_as_the_app_login()
    {
        var database = SqlServerFixture.NewDatabaseName();
        var admin = sql.ConnectionStringFor(database);
        var first = TestDatabases.Provision(admin);
        var again = TestDatabases.Provision(admin);
        again.Should().Be(first);

        var provisioner = new DatabaseProvisioner(NullLogger<DatabaseProvisioner>.Instance);
        var asAdmin = () => provisioner.ProvisionAsync(admin, admin, new SqlConnectionStringBuilder(admin) { InitialCatalog = database + "_audit" }.ConnectionString, null, Token);
        (await asAdmin.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("must not sign in as the administrator");

        var sameDatabase = () => provisioner.ProvisionAsync(admin, first.App, first.App, null, Token);
        (await sameDatabase.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("its own database");
    }

    private async Task<List<AuditRow>> EntriesAsync(Guid targetId)
    {
        await using var connection = new SqlConnection(AdminAudit);
        await connection.OpenAsync(Token);
        await using var command = new SqlCommand(
            "SELECT [OutboxMessageId], [Action], [WorkspaceId], [ActorUserId], [TargetType], [TargetId], [DetailsJson] FROM [AuditEntries] WHERE [TargetId] = @id",
            connection);
        command.Parameters.AddWithValue("@id", targetId);
        var rows = new List<AuditRow>();
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            var row = new AuditRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetString(6));
            rows.Add(row);
        }

        return rows;
    }

    private sealed record AuditRow(Guid OutboxMessageId, string Action, Guid? WorkspaceId, Guid? ActorUserId, string TargetType, Guid? TargetId, string? DetailsJson)
    {
        public string Raw => $"{Action} {TargetType} {DetailsJson}";
    }
}
