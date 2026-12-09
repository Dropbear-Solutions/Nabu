using DotNet.Testcontainers.Builders;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(Nabu.E2ETests.Infrastructure.SqlServerFixture))]

// Each class starts its own server and browser; running them one at a time keeps the machine responsive.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace Nabu.E2ETests.Infrastructure;

/// <summary>
/// One SQL Server container (with Full-Text Search, built from deploy/sqlserver/Dockerfile) for the whole run; each
/// test class gets its own database. Set NABU_TEST_SQL_IMAGE to use an image that is already built, or
/// NABU_TEST_SQL_SERVER to an administrator's connection string to a SQL Server that is already running (with Full-Text
/// Search): then no container is started and Docker is not needed, which is how the suite runs on a network with no
/// route to the internet (DEP-12, eng/airgap/run-e2e.sh).
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private MsSqlContainer? _container;
    private string? _server;

    public async ValueTask InitializeAsync()
    {
        _server = Environment.GetEnvironmentVariable("NABU_TEST_SQL_SERVER");
        if (!string.IsNullOrWhiteSpace(_server))
        {
            return;
        }

        var image = Environment.GetEnvironmentVariable("NABU_TEST_SQL_IMAGE");
        if (string.IsNullOrWhiteSpace(image))
        {
            var built = new ImageFromDockerfileBuilder()
                .WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), "deploy/sqlserver")
                .WithName("nabu-sqlserver-fts:2025")
                .WithCleanUp(false)
                .WithDeleteIfExists(false)
                .Build();
            await built.CreateAsync();
            image = built.FullName;
        }

        _container = new MsSqlBuilder(image).Build();
        await _container.StartAsync();
    }

    public string NewDatabaseConnectionString()
    {
        var builder = new SqlConnectionStringBuilder(_server is { Length: > 0 } server ? server : _container!.GetConnectionString())
        {
            InitialCatalog = "nabu_e2e_" + Guid.NewGuid().ToString("N")[..12],
            TrustServerCertificate = true,
        };
        return builder.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
