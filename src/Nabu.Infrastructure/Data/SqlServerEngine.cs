using Microsoft.Data.SqlClient;

namespace Nabu.Infrastructure.Data;

/// <summary>DEP-04 (ADR 0086): the kinds of SQL Server Nabu runs on, which differ in what an administrator may do.</summary>
public enum SqlEngineKind
{
    /// <summary>SQL Server on a computer or in a container (any edition, Express included).</summary>
    SqlServer,

    /// <summary>
    /// Azure SQL Database: no <c>BACKUP DATABASE</c> (Azure keeps point-in-time backups itself), logins that take only a
    /// password, and databases whose size and price are chosen when they are made.
    /// </summary>
    AzureSqlDatabase,

    /// <summary>Azure SQL Managed Instance: SQL Server's logins and databases, but backups only to a URL, which Nabu does not write.</summary>
    AzureSqlManagedInstance,
}

/// <summary>
/// DEP-04 (ADR 0086): tells which kind of SQL Server a connection reaches, from <c>SERVERPROPERTY('EngineEdition')</c>
/// (5 Azure SQL Database, 8 Managed Instance). Tests replace it to take the Azure paths on a SQL Server container.
/// </summary>
public class SqlServerEngine
{
    public virtual async Task<SqlEngineKind> DetectAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)", connection);
        return await command.ExecuteScalarAsync(cancellationToken) switch
        {
            5 => SqlEngineKind.AzureSqlDatabase,
            8 => SqlEngineKind.AzureSqlManagedInstance,
            _ => SqlEngineKind.SqlServer,
        };
    }

    /// <summary>Whether the server writes no backups Nabu can copy: Azure keeps the databases' backups itself.</summary>
    public static bool KeepsItsOwnBackups(SqlEngineKind kind) => kind is SqlEngineKind.AzureSqlDatabase or SqlEngineKind.AzureSqlManagedInstance;
}
