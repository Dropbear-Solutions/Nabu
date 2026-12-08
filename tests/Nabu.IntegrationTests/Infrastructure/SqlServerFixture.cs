using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(typeof(Nabu.IntegrationTests.Infrastructure.SqlServerFixture))]

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>
/// One SQL Server container (with Full-Text Search, built from deploy/sqlserver/Dockerfile) for the whole test run.
/// Each test class gets its own database. Set NABU_TEST_SQL_IMAGE to use an image that is already built, or
/// NABU_TEST_SQL_SERVER to the connection string of a server that is already running (with Full-Text Search), which
/// keeps its databases after the run: the performance tests can then reuse what they seeded.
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
                .WithName("nabu-sqlserver-fts:2022")
                .WithCleanUp(false)
                .WithDeleteIfExists(false)
                .Build();
            await built.CreateAsync();
            image = built.FullName;
        }

        _container = new MsSqlBuilder(image).Build();
        await _container.StartAsync();
    }

    /// <summary>A connection string for a new, empty database on the shared server.</summary>
    public string NewDatabaseConnectionString() => ConnectionStringFor(NewDatabaseName());

    /// <summary>A unique name for a database on the shared server.</summary>
    public static string NewDatabaseName() => "nabu_" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>A connection string (as the server administrator) for <paramref name="database"/>.</summary>
    public string ConnectionStringFor(string database)
    {
        var builder = new SqlConnectionStringBuilder(string.IsNullOrWhiteSpace(_server) ? _container!.GetConnectionString() : _server)
        {
            InitialCatalog = database,
            TrustServerCertificate = true,
        };
        return builder.ConnectionString;
    }

    /// <summary>Writes a file into the SQL Server container, readable by the server (backups to restore).</summary>
    public Task CopyToContainerAsync(byte[] content, string path) =>
        (_container ?? throw new InvalidOperationException("NABU_TEST_SQL_SERVER is set: there is no container to copy into.")).CopyAsync(content, path, 0, 0, Unix.FileMode644, TestContext.Current.CancellationToken);

    /// <summary>Reads a file the server wrote inside its container (backups it made).</summary>
    public Task<byte[]> ReadFromContainerAsync(string path) =>
        (_container ?? throw new InvalidOperationException("NABU_TEST_SQL_SERVER is set: there is no container to read from.")).ReadFileAsync(path, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
