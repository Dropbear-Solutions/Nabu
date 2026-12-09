using System.Collections.Concurrent;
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
/// keeps the databases the run does not drop: the performance tests can then reuse what they seeded.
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

        // A full run makes hundreds of databases. They copy model, whose files grow 64 MB at a time, so each test
        // database would take about 80 MB for a few MB of data; with 8 MB steps and no log kept for point-in-time
        // restores it takes about 24 MB. Only the test container is changed, never a server given in NABU_TEST_SQL_SERVER.
        await using var master = new SqlConnection(ConnectionStringFor("master"));
        await master.OpenAsync();
        await using var model = master.CreateCommand();
        model.CommandText = """
            ALTER DATABASE model MODIFY FILE (NAME = modeldev, FILEGROWTH = 8MB);
            ALTER DATABASE model MODIFY FILE (NAME = modellog, FILEGROWTH = 8MB);
            ALTER DATABASE model SET RECOVERY SIMPLE;
            """;
        await model.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// A connection string for a new, empty database on the shared server. The database (and its audit database) is
    /// dropped when the last <see cref="NabuAppFactory"/> on it is disposed, so a run does not fill the disk with
    /// hundreds of them. A test that starts the app again on the same database after disposing it uses
    /// <see cref="NewDatabaseName"/> with <see cref="ConnectionStringFor"/> instead, which is kept.
    /// </summary>
    public string NewDatabaseConnectionString()
    {
        var database = NewDatabaseName();
        Disposable.TryAdd(database, 0);
        return ConnectionStringFor(database);
    }

    /// <summary>The databases <see cref="NewDatabaseConnectionString"/> made, dropped with their last app.</summary>
    internal static ConcurrentDictionary<string, byte> Disposable { get; } = new(StringComparer.OrdinalIgnoreCase);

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
