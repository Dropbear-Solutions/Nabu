using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure;
using Nabu.Infrastructure.Audit;
using NSubstitute;

namespace Nabu.UnitTests.Audit;

/// <summary>ADM-04 (ADR 0023): <c>Audit:Enabled</c> switches the audit log off in a testing environment, and only there.</summary>
public sealed class AuditSwitchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_switched_off_audit_log_refuses_to_start_in_Production()
    {
        var verify = () => Database(enabled: false, Environments.Production, out _).VerifyAsync(Ct);

        (await verify.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*Audit:Enabled is false*");
    }

    [Theory]
    [InlineData("Testing")]
    [InlineData("Development")]
    public async Task A_switched_off_audit_log_starts_without_its_database_outside_Production(string environment)
    {
        var database = Database(enabled: false, environment, out var scopes);

        await database.VerifyAsync(Ct);

        scopes.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task A_switched_off_audit_log_is_ready_without_its_database()
    {
        var database = Database(enabled: false, "Testing", out var scopes);
        var check = new AuditDatabaseHealthCheck(database, Options.Create(new AuditOptions { Enabled = false }));

        var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = new("audit-database", check, HealthStatus.Unhealthy, null) }, Ct);

        result.Status.Should().Be(HealthStatus.Healthy);
        scopes.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task A_switched_off_audit_log_needs_no_audit_connection_and_reads_as_empty()
    {
        await using var provider = Services(new() { ["Audit:Enabled"] = "false" });
        await using var scope = provider.CreateAsyncScope();
        var log = scope.ServiceProvider.GetRequiredService<AuditLogService>();

        var page = await log.ListAsync(new AuditFilter(Guid.NewGuid()), before: null, pageSize: 10, Ct);
        var all = await log.AllAsync(new AuditFilter(Guid.NewGuid()), Ct).ToListAsync(Ct);

        page.Entries.Should().BeEmpty();
        page.Older.Should().BeNull();
        all.Should().BeEmpty();
    }

    [Fact]
    public async Task A_switched_off_audit_log_fails_loudly_if_its_database_is_used_anyway()
    {
        await using var provider = Services(new() { ["Audit:Enabled"] = "false" });
        await using var scope = provider.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        var read = () => audit.AuditEntries.CountAsync(Ct);

        await read.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void A_kept_audit_log_still_needs_its_connection()
    {
        using var provider = Services([]);
        using var scope = provider.CreateScope();

        var resolve = () => scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        resolve.Should().Throw<InvalidOperationException>().WithMessage("ConnectionStrings:Audit is not set*");
    }

    private static AuditDatabase Database(bool enabled, string environmentName, out IServiceScopeFactory scopes)
    {
        scopes = Substitute.For<IServiceScopeFactory>();
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(environmentName);
        return new AuditDatabase(scopes, Options.Create(new AuditOptions { Enabled = enabled }), environment, NullLogger<AuditDatabase>.Instance);
    }

    /// <summary>The infrastructure as the server registers it, with no audit connection string.</summary>
    private static ServiceProvider Services(Dictionary<string, string?> settings)
    {
        settings["ConnectionStrings:Default"] = "Server=nowhere.invalid;Database=Nabu";
        settings["PublicBaseUrl"] = "https://nabu.test";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration);
        services.AddNabuInfrastructure(configuration);
        return services.BuildServiceProvider();
    }
}
