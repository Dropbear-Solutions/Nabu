using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Platform;

/// <summary>
/// ADR 0086: <c>db provision</c> on Azure SQL Database, taken here on the SQL Server container by telling the
/// provisioner it is Azure: everything it does there (a login with only a password, no CREATE DATABASE) is also valid on
/// SQL Server. It never creates a database, and says so when one is missing; with the databases made first, it gives
/// Nabu its login and the same rights as anywhere else.
/// </summary>
public sealed class AzureSqlProvisioningTests(SqlServerFixture sql)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DatabaseProvisioner AzureProvisioner() => new(NullLogger<DatabaseProvisioner>.Instance, new AzureSqlDatabaseEngine());

    [Fact]
    public async Task On_Azure_SQL_Database_a_missing_database_is_asked_for_and_never_created()
    {
        var database = SqlServerFixture.NewDatabaseName();
        var (admin, app, audit) = Connections(database);

        var provision = () => AzureProvisioner().ProvisionAsync(admin, app, audit, null, Ct);

        (await provision.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain($"The database {database} does not exist on this Azure SQL server").And.Contain("az sql db create");
        (await ExistsAsync(admin, database)).Should().BeFalse("on Azure the database's tier and price are the organisation's to choose");
        (await ExistsAsync(admin, database + "_audit")).Should().BeFalse();
    }

    [Fact]
    public async Task On_Azure_SQL_Database_the_databases_made_first_get_Nabus_login_and_rights()
    {
        var database = SqlServerFixture.NewDatabaseName();
        var (admin, app, audit) = Connections(database);
        await ExecuteAsync(admin, $"CREATE DATABASE [{database}]; CREATE DATABASE [{database}_audit];");

        await AzureProvisioner().ProvisionAsync(admin, app, audit, null, Ct);
        await AzureProvisioner().ProvisionAsync(admin, app, audit, null, Ct);

        // The login was made with only its password, as Azure SQL Database takes it: no default database of Nabu's.
        var login = new SqlConnectionStringBuilder(app).UserID;
        (await ScalarAsync(admin, $"SELECT default_database_name FROM sys.server_principals WHERE [name] = N'{login}'")).Should().Be("master");

        // Nabu owns its database and may only add and read audit entries, as on SQL Server.
        (await ScalarAsync(app, "SELECT CAST(IS_MEMBER('db_owner') AS int)")).Should().Be(1);
        (await ScalarAsync(audit, "SELECT CAST(HAS_PERMS_BY_NAME('dbo.AuditEntries', 'OBJECT', 'INSERT') AS int)")).Should().Be(1);
        (await ScalarAsync(audit, "SELECT CAST(HAS_PERMS_BY_NAME('dbo.AuditEntries', 'OBJECT', 'UPDATE') AS int)")).Should().Be(0);
        (await ScalarAsync(audit, "SELECT CAST(HAS_PERMS_BY_NAME('dbo.AuditEntries', 'OBJECT', 'DELETE') AS int)")).Should().Be(0);
    }

    [Fact]
    public async Task A_user_left_without_its_login_by_a_restore_is_mapped_to_the_login_again()
    {
        var database = SqlServerFixture.NewDatabaseName();
        var (admin, app, audit) = Connections(database);
        await ExecuteAsync(admin, $"CREATE DATABASE [{database}]; CREATE DATABASE [{database}_audit];");
        await AzureProvisioner().ProvisionAsync(admin, app, audit, null, Ct);

        // As after a restore on another server: a login of the same name, with another SID than the databases' users.
        var login = new SqlConnectionStringBuilder(app);
        await ExecuteAsync(admin, $"DROP LOGIN [{login.UserID}]; CREATE LOGIN [{login.UserID}] WITH PASSWORD = N'{login.Password}';");
        var orphaned = () => ScalarAsync(new SqlConnectionStringBuilder(app) { Pooling = false }.ConnectionString, "SELECT 1");
        await orphaned.Should().ThrowAsync<SqlException>();

        await AzureProvisioner().ProvisionAsync(admin, app, audit, null, Ct);

        (await ScalarAsync(app, "SELECT CAST(IS_MEMBER('db_owner') AS int)")).Should().Be(1);
        (await ScalarAsync(audit, "SELECT CAST(HAS_PERMS_BY_NAME('dbo.AuditEntries', 'OBJECT', 'INSERT') AS int)")).Should().Be(1);
    }

    private (string Admin, string App, string Audit) Connections(string database)
    {
        var admin = sql.ConnectionStringFor(database);
        var app = new SqlConnectionStringBuilder(admin) { UserID = "app_" + database, Password = "N@bu-Azure-" + database[^8..] + "-X1" }.ConnectionString;
        var audit = new SqlConnectionStringBuilder(app) { InitialCatalog = database + "_audit" }.ConnectionString;
        return (admin, app, audit);
    }

    private static async Task<bool> ExistsAsync(string admin, string database) =>
        await ScalarAsync(new SqlConnectionStringBuilder(admin) { InitialCatalog = "master" }.ConnectionString, $"SELECT CAST(CASE WHEN DB_ID(N'{database}') IS NULL THEN 0 ELSE 1 END AS int)") is 1;

    private static async Task ExecuteAsync(string admin, string sql)
    {
        await using var connection = new SqlConnection(new SqlConnectionStringBuilder(admin) { InitialCatalog = "master" }.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    /// <summary>The SQL Server container, told to behave as Azure SQL Database.</summary>
    private sealed class AzureSqlDatabaseEngine : SqlServerEngine
    {
        public override Task<SqlEngineKind> DetectAsync(SqlConnection connection, CancellationToken cancellationToken) => Task.FromResult(SqlEngineKind.AzureSqlDatabase);
    }
}
