using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Nabu.Infrastructure.Audit;

namespace Nabu.Infrastructure.Data;

/// <summary>
/// ADR 0023: <c>db provision</c>. With an administrator's connection (<c>ConnectionStrings:Admin</c>), it creates or
/// updates everything the application needs but must not be able to do itself:
/// <list type="bullet">
/// <item>the main database and the audit database, if they do not exist;</item>
/// <item>the application's own login (from <c>ConnectionStrings:Default</c>), with that password;</item>
/// <item>the login as owner of the main database, so migrations at start-up keep working (DEP-05);</item>
/// <item>the audit database's schema, and the login there with only INSERT and SELECT on the audit tables.</item>
/// </list>
/// Every step is idempotent, so it runs before each start (the Docker Compose file does that).
/// </summary>
public sealed class DatabaseProvisioner(ILogger<DatabaseProvisioner> logger)
{
    public const string AdminConnectionName = "Admin";
    public const string AuditConnectionName = "Audit";

    /// <summary>Reads the three connection strings from configuration and provisions.</summary>
    public Task ProvisionAsync(IConfiguration configuration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return ProvisionAsync(
            Required(configuration, AdminConnectionName, "an administrator's connection to the server, for example as sa"),
            Required(configuration, "Default", "Nabu's own connection to its database"),
            Required(configuration, AuditConnectionName, "Nabu's own connection to its audit database"),
            configuration["Database:AppLogin"],
            cancellationToken);
    }

    /// <param name="adminConnectionString">An administrator's connection to the server.</param>
    /// <param name="appConnectionString">The application's connection to its main database.</param>
    /// <param name="auditConnectionString">The application's connection to the audit database, with the same login.</param>
    /// <param name="windowsLogin">For Windows authentication, the login the application runs as (for example <c>IIS APPPOOL\Nabu</c>).</param>
    public async Task ProvisionAsync(string adminConnectionString, string appConnectionString, string auditConnectionString, string? windowsLogin, CancellationToken cancellationToken)
    {
        var app = new SqlConnectionStringBuilder(appConnectionString);
        var auditApp = new SqlConnectionStringBuilder(auditConnectionString);
        var admin = new SqlConnectionStringBuilder(adminConnectionString) { InitialCatalog = "master" };
        var main = Database(app, "ConnectionStrings:Default");
        var audit = Database(auditApp, "ConnectionStrings:Audit");
        if (string.Equals(main, audit, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The audit log needs its own database: ConnectionStrings:Audit must name a different database than ConnectionStrings:Default.");
        }

        var login = LoginOf(app, windowsLogin);
        if (!string.Equals(LoginOf(auditApp, windowsLogin), login, StringComparison.OrdinalIgnoreCase) || (!app.IntegratedSecurity && app.Password != auditApp.Password))
        {
            throw new InvalidOperationException("ConnectionStrings:Default and ConnectionStrings:Audit must sign in as the same login with the same password.");
        }

        if (!admin.IntegratedSecurity && string.Equals(admin.UserID, login, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Nabu needs its own login: ConnectionStrings:Default must not sign in as the administrator of ConnectionStrings:Admin.");
        }

        await using (var master = new SqlConnection(admin.ConnectionString))
        {
            await master.OpenAsync(cancellationToken);
            await CreateDatabaseAsync(master, main, cancellationToken);
            await CreateDatabaseAsync(master, audit, cancellationToken);
            await EnsureLoginAsync(master, login, app.IntegratedSecurity ? null : app.Password, main, cancellationToken);
            await RefuseAdministratorAsync(master, login, cancellationToken);
        }

        admin.InitialCatalog = main;
        await using (var mainDb = new SqlConnection(admin.ConnectionString))
        {
            await mainDb.OpenAsync(cancellationToken);
            await EnsureUserAsync(mainDb, login, cancellationToken);
            await ExecuteAsync(mainDb, "IF IS_ROLEMEMBER('db_owner', @user) = 0 BEGIN DECLARE @sql nvarchar(max) = N'ALTER ROLE db_owner ADD MEMBER ' + QUOTENAME(@user); EXEC (@sql); END", cancellationToken, ("@user", login));
        }

        admin.InitialCatalog = audit;
        await using (var auditDb = new AuditDbContext(new DbContextOptionsBuilder<AuditDbContext>().UseSqlServer(admin.ConnectionString).Options))
        {
            var pending = (await auditDb.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
            if (pending.Count > 0)
            {
                logger.LogInformation("Applying {Count} audit database migration(s): {Migrations}", pending.Count, string.Join(", ", pending));
                await auditDb.Database.MigrateAsync(cancellationToken);
            }
        }

        await using (var auditDb = new SqlConnection(admin.ConnectionString))
        {
            await auditDb.OpenAsync(cancellationToken);
            await EnsureUserAsync(auditDb, login, cancellationToken);
            await LimitAuditUserAsync(auditDb, login, cancellationToken);
        }

        logger.LogInformation("Provisioned database {Main} and audit database {Audit} for login {Login}.", main, audit, login);
    }

    private static string Required(IConfiguration configuration, string name, string description) =>
        configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"ConnectionStrings:{name} is not set: it must be {description}. Supply it as the environment variable ConnectionStrings__{name}.");

    private static string Database(SqlConnectionStringBuilder builder, string setting) =>
        builder.InitialCatalog is { Length: > 0 } name ? name : throw new InvalidOperationException($"{setting} must name a database (Database=...).");

    private static string LoginOf(SqlConnectionStringBuilder builder, string? windowsLogin)
    {
        if (builder.IntegratedSecurity)
        {
            return windowsLogin is { Length: > 0 } name
                ? name
                : throw new InvalidOperationException("With Windows authentication, set Database:AppLogin to the Windows account Nabu runs as, for example IIS APPPOOL\\Nabu.");
        }

        if (builder.UserID is not { Length: > 0 } user || builder.Password is not { Length: > 0 })
        {
            throw new InvalidOperationException("ConnectionStrings:Default must sign in with Nabu's own SQL login: set User Id and Password.");
        }

        return builder.Password.Length > 128
            ? throw new InvalidOperationException("The password of Nabu's database login can be at most 128 characters.")
            : user;
    }

    private Task CreateDatabaseAsync(SqlConnection master, string name, CancellationToken cancellationToken)
    {
        logger.LogDebug("Making sure database {Database} exists.", name);
        return ExecuteAsync(master, "IF DB_ID(@name) IS NULL BEGIN DECLARE @sql nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(@name); EXEC (@sql); END", cancellationToken, ("@name", name));
    }

    /// <summary>Creates the login, or sets its password to the configured one (so changing it in the settings is enough).</summary>
    private static Task EnsureLoginAsync(SqlConnection master, string login, string? password, string defaultDatabase, CancellationToken cancellationToken) =>
        password is null
            ? ExecuteAsync(master, "IF SUSER_ID(@login) IS NULL BEGIN DECLARE @sql nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@login) + N' FROM WINDOWS'; EXEC (@sql); END", cancellationToken, ("@login", login))
            : ExecuteAsync(
                master,
                """
                DECLARE @sql nvarchar(max) = CASE WHEN SUSER_ID(@login) IS NULL
                    THEN N'CREATE LOGIN ' + QUOTENAME(@login) + N' WITH PASSWORD = ' + QUOTENAME(@password, N'''') + N', CHECK_POLICY = ON, DEFAULT_DATABASE = ' + QUOTENAME(@database)
                    ELSE N'ALTER LOGIN ' + QUOTENAME(@login) + N' WITH PASSWORD = ' + QUOTENAME(@password, N'''') END;
                EXEC (@sql);
                """,
                cancellationToken,
                ("@login", login),
                ("@password", password),
                ("@database", defaultDatabase));

    private static async Task RefuseAdministratorAsync(SqlConnection master, string login, CancellationToken cancellationToken)
    {
        await using var command = Command(master, "SELECT CAST(ISNULL(IS_SRVROLEMEMBER('sysadmin', @login), 0) AS bit);", ("@login", login));
        if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
        {
            throw new InvalidOperationException($"The login {login} is a server administrator, so it could change the audit log. Give Nabu a login of its own.");
        }
    }

    /// <summary>Creates the database user for the login, or maps it again after a restore from another server.</summary>
    private static Task EnsureUserAsync(SqlConnection database, string login, CancellationToken cancellationToken) =>
        ExecuteAsync(
            database,
            """
            DECLARE @sql nvarchar(max) = CASE
                WHEN USER_ID(@login) IS NULL THEN N'CREATE USER ' + QUOTENAME(@login) + N' FOR LOGIN ' + QUOTENAME(@login)
                WHEN (SELECT [sid] FROM sys.database_principals WHERE [name] = @login) <> SUSER_SID(@login) THEN N'ALTER USER ' + QUOTENAME(@login) + N' WITH LOGIN = ' + QUOTENAME(@login)
                ELSE N'' END;
            EXEC (@sql);
            """,
            cancellationToken,
            ("@login", login));

    /// <summary>
    /// In the audit database the login may only add and read entries: it leaves every role, loses any other
    /// permission, may not own the database, and is denied UPDATE, DELETE and ALTER on the audit table. (CONTROL is
    /// not denied: denying it would deny INSERT and SELECT too.)
    /// </summary>
    private static Task LimitAuditUserAsync(SqlConnection database, string login, CancellationToken cancellationToken) =>
        ExecuteAsync(
            database,
            """
            DECLARE @statement nvarchar(max) = N'';
            IF SUSER_SNAME((SELECT [owner_sid] FROM sys.databases WHERE [name] = DB_NAME())) = @login
                SET @statement = N'ALTER AUTHORIZATION ON DATABASE::' + QUOTENAME(DB_NAME()) + N' TO ' + QUOTENAME(SUSER_SNAME()) + N';';

            SELECT @statement += N'ALTER ROLE ' + QUOTENAME(r.[name]) + N' DROP MEMBER ' + QUOTENAME(@login) + N';'
            FROM sys.database_role_members m
            JOIN sys.database_principals r ON r.[principal_id] = m.[role_principal_id]
            WHERE m.[member_principal_id] = USER_ID(@login);
            SELECT @statement += N'REVOKE ' + p.[permission_name] + N' ON '
                + CASE p.[class] WHEN 0 THEN N'DATABASE::' + QUOTENAME(DB_NAME())
                                 ELSE QUOTENAME(OBJECT_SCHEMA_NAME(p.[major_id])) + N'.' + QUOTENAME(OBJECT_NAME(p.[major_id])) END
                + N' FROM ' + QUOTENAME(@login) + N' CASCADE;'
            FROM sys.database_permissions p
            WHERE p.[grantee_principal_id] = USER_ID(@login) AND p.[class] IN (0, 1) AND NOT (p.[class] = 0 AND p.[permission_name] = N'CONNECT');
            SET @statement += N'GRANT SELECT, INSERT ON [dbo].[AuditEntries] TO ' + QUOTENAME(@login) + N';'
                + N'DENY UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON [dbo].[AuditEntries] TO ' + QUOTENAME(@login) + N';'
                + N'GRANT SELECT ON [dbo].[__EFMigrationsHistory] TO ' + QUOTENAME(@login) + N';'
                + N'DENY INSERT, UPDATE, DELETE, ALTER, TAKE OWNERSHIP ON [dbo].[__EFMigrationsHistory] TO ' + QUOTENAME(@login) + N';';
            EXEC (@statement);
            """,
            cancellationToken,
            ("@login", login));

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, string Value)[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SqlCommand Command(SqlConnection connection, string sql, params (string Name, string Value)[] parameters)
    {
        var command = new SqlCommand(sql, connection) { CommandTimeout = 300 };
        foreach (var (name, value) in parameters)
        {
            command.Parameters.Add(new SqlParameter(name, System.Data.SqlDbType.NVarChar, 256) { Value = value });
        }

        return command;
    }
}
