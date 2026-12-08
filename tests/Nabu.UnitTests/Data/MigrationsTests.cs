using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Infrastructure.Data;
using Nabu.Web.Accounts;

namespace Nabu.UnitTests.Data;

/// <summary>
/// DEP-05: start-up refuses to migrate when the migrations do not describe the model the app builds, so both the
/// model <c>dotnet ef</c> sees and the model the running app sees must match the snapshot. Neither needs a database.
/// </summary>
public sealed class MigrationsTests
{
    private const string UnusedConnection = "Server=unused;Database=unused;TrustServerCertificate=true";

    [Fact]
    public void The_design_time_model_matches_the_migrations()
    {
        using var db = new DesignTimeDbContextFactory().CreateDbContext([]);

        db.Database.HasPendingModelChanges().Should().BeFalse("run 'dotnet ef migrations add' after changing the model");
    }

    [Fact]
    public void The_audit_database_model_matches_its_migrations()
    {
        using var audit = new Nabu.Infrastructure.Audit.AuditDesignTimeDbContextFactory().CreateDbContext([]);

        audit.Database.HasPendingModelChanges().Should().BeFalse("run 'dotnet ef migrations add --context AuditDbContext --output-dir Data/AuditMigrations' after changing it");
    }

    [Fact]
    public void The_runtime_model_matches_the_migrations()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNabuAccounts();
        services.AddDbContext<NabuDbContext>(options => options.UseSqlServer(UnusedConnection));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();

        db.Database.HasPendingModelChanges().Should().BeFalse(
            "the app's Identity store options must match the design-time factory (see IdentityStore)");
    }
}
