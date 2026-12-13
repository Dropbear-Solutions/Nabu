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
/// <para>
/// ADR 0086: on Azure SQL Database it does not create the databases, whose service tier (and so their price)
/// is chosen when they are made: it asks for them to be made first. Its logins take only a password there. Nabu may also
/// sign in as a Microsoft Entra identity (a managed identity, for example) rather than a SQL login: the connection string
/// says <c>Authentication=Active Directory ...</c>, <c>Database:AppLogin</c> names the identity, and the identity becomes
/// a user of each database (<c>FROM EXTERNAL PROVIDER</c>), which needs the administrator's connection to be Entra's too.
/// </para>
/// </summary>
public sealed class DatabaseProvisioner(ILogger<DatabaseProvisioner> logger, SqlServerEngine? engine = null)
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
    /// <param name="windowsLogin">
    /// For Windows authentication, the login the application runs as (for example <c>IIS APPPOOL\Nabu</c>); for Microsoft
    /// Entra authentication, the identity's name as Entra ID shows it (<c>Database:AppLogin</c>).
    /// </param>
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

        var entra = IsEntra(app);
        var login = LoginOf(app, windowsLogin);
        if (IsEntra(auditApp) != entra
            || !string.Equals(LoginOf(auditApp, windowsLogin), login, StringComparison.OrdinalIgnoreCase)
            || (!app.IntegratedSecurity && !entra && app.Password != auditApp.Password))
        {
            throw new InvalidOperationException("ConnectionStrings:Default and ConnectionStrings:Audit must sign in as the same login with the same password.");
        }

        if (!admin.IntegratedSecurity && !IsEntra(admin) && string.Equals(admin.UserID, login, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Nabu needs its own login: ConnectionStrings:Default must not sign in as the administrator of ConnectionStrings:Admin.");
        }

        byte[]? loginSid;
        await using (var master = new SqlConnection(admin.ConnectionString))
        {
            await master.OpenAsync(cancellationToken);
            var azureSqlDatabase = await (engine ?? new SqlServerEngine()).DetectAsync(master, cancellationToken) == SqlEngineKind.AzureSqlDatabase;
            foreach (var database in new[] { main, audit })
            {
                await (azureSqlDatabase ? RequireDatabaseAsync(master, database, cancellationToken) : CreateDatabaseAsync(master, database, cancellationToken));
            }

            // An Entra identity has no login on the server: it is a user of each database (below).
            if (!entra)
            {
                await EnsureLoginAsync(master, login, app.IntegratedSecurity ? null : app.Password, main, azureSqlDatabase, cancellationToken);
                await RefuseAdministratorAsync(master, login, cancellationToken);
            }

            loginSid = await LoginSidAsync(master, login, cancellationToken);
        }

        admin.InitialCatalog = main;
        await using (var mainDb = new SqlConnection(admin.ConnectionString))
        {
            await mainDb.OpenAsync(cancellationToken);
            await EnsureUserAsync(mainDb, login, loginSid, entra, cancellationToken);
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
            await EnsureUserAsync(auditDb, login, loginSid, entra, cancellationToken);
            await LimitAuditUserAsync(auditDb, login, loginSid, cancellationToken);
        }

        logger.LogInformation("Provisioned database {Main} and audit database {Audit} for login {Login}.", main, audit, login);
    }

    private static string Required(IConfiguration configuration, string name, string description) =>
        configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"ConnectionStrings:{name} is not set: it must be {description}. Supply it as the environment variable ConnectionStrings__{name}.");

    private static string Database(SqlConnectionStringBuilder builder, string setting) =>
        builder.InitialCatalog is { Length: > 0 } name ? name : throw new InvalidOperationException($"{setting} must name a database (Database=...).");

    /// <summary>ADR 0086: whether a connection signs in with Microsoft Entra ID (<c>Authentication=Active Directory ...</c>).</summary>
    internal static bool IsEntra(SqlConnectionStringBuilder builder) =>
        builder.Authentication is not (SqlAuthenticationMethod.NotSpecified or SqlAuthenticationMethod.SqlPassword);

    private static string LoginOf(SqlConnectionStringBuilder builder, string? windowsLogin)
    {
        if (builder.IntegratedSecurity)
        {
            return windowsLogin is { Length: > 0 } name
                ? name
                : throw new InvalidOperationException("With Windows authentication, set Database:AppLogin to the Windows account Nabu runs as, for example IIS APPPOOL\\Nabu.");
        }

        if (IsEntra(builder))
        {
            return windowsLogin is { Length: > 0 } identity
                ? identity
                : throw new InvalidOperationException(
                    "With Microsoft Entra authentication (Authentication=Active Directory ...), set Database:AppLogin to the name of the identity Nabu signs in as, as Entra ID shows it (a managed identity's or an app registration's name).");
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

    /// <summary>
    /// ADR 0086: on Azure SQL Database, CREATE DATABASE with no options makes a General Purpose database with
    /// two vCores, at a price nobody chose: the databases are made first, at the tier the organisation wants. It looks in
    /// <c>sys.databases</c>: on Azure SQL Database, <c>DB_ID</c> returns NULL for every database but the current one.
    /// </summary>
    private static async Task RequireDatabaseAsync(SqlConnection master, string name, CancellationToken cancellationToken)
    {
        await using var command = Command(master, "SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.databases WHERE [name] = @name) THEN 1 ELSE 0 END AS bit);", ("@name", name));
        if (!(bool)(await command.ExecuteScalarAsync(cancellationToken))!)
        {
            throw new InvalidOperationException(
                $"The database {name} does not exist on this Azure SQL server. Nabu does not create databases on Azure SQL Database, whose service tier "
                + $"(and price) is yours to choose: create {name} first, in the Azure portal or with \"az sql db create --name {name} ...\", then run this "
                + "again. See docs/install.md (Azure SQL Database).");
        }
    }

    /// <summary>
    /// Creates the login, or sets its password to the configured one (so changing it in the settings is enough). On Azure
    /// SQL Database a login takes only its password: the password policy always applies there, and there is no default
    /// database to give. A login with a password is looked for in <c>sys.sql_logins</c>, as Azure SQL Database has no
    /// <c>SUSER_ID</c>; a Windows login is SQL Server's only.
    /// </summary>
    private static Task EnsureLoginAsync(SqlConnection master, string login, string? password, string defaultDatabase, bool azureSqlDatabase, CancellationToken cancellationToken) =>
        password is null
            ? ExecuteAsync(master, "IF SUSER_ID(@login) IS NULL BEGIN DECLARE @sql nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@login) + N' FROM WINDOWS'; EXEC (@sql); END", cancellationToken, ("@login", login))
            : ExecuteAsync(
                master,
                """
                DECLARE @sql nvarchar(max) = CASE WHEN NOT EXISTS (SELECT 1 FROM sys.sql_logins WHERE [name] = @login)
                    THEN N'CREATE LOGIN ' + QUOTENAME(@login) + N' WITH PASSWORD = ' + QUOTENAME(@password, N'''')
                        + CASE WHEN @azure = N'1' THEN N'' ELSE N', CHECK_POLICY = ON, DEFAULT_DATABASE = ' + QUOTENAME(@database) END
                    ELSE N'ALTER LOGIN ' + QUOTENAME(@login) + N' WITH PASSWORD = ' + QUOTENAME(@password, N'''') END;
                EXEC (@sql);
                """,
                cancellationToken,
                ("@login", login),
                ("@password", password),
                ("@database", defaultDatabase),
                ("@azure", azureSqlDatabase ? "1" : "0"));

    private static async Task RefuseAdministratorAsync(SqlConnection master, string login, CancellationToken cancellationToken)
    {
        await using var command = Command(master, "SELECT CAST(ISNULL(IS_SRVROLEMEMBER('sysadmin', @login), 0) AS bit);", ("@login", login));
        if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
        {
            throw new InvalidOperationException($"The login {login} is a server administrator, so it could change the audit log. Give Nabu a login of its own.");
        }
    }

    /// <summary>
    /// The SID of the login, read in <c>master</c> for the steps in each database: there, on Azure SQL Database,
    /// <c>SUSER_SID</c> and <c>SUSER_SNAME</c> only know the administrator's own login. NULL for an Entra identity with no login.
    /// </summary>
    private static async Task<byte[]?> LoginSidAsync(SqlConnection master, string login, CancellationToken cancellationToken)
    {
        await using var command = Command(
            master,
            "SELECT TOP (1) [sid] FROM (SELECT [sid] FROM sys.sql_logins WHERE [name] = @login UNION ALL SELECT [sid] FROM sys.server_principals WHERE [name] = @login) AS [logins];",
            ("@login", login));
        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }

    /// <summary>
    /// Creates the database user for the login, or maps it again after a restore from another server. An Entra identity
    /// is a user of its own (<c>FROM EXTERNAL PROVIDER</c>, ADR 0086), which only an Entra administrator may create.
    /// </summary>
    private static async Task EnsureUserAsync(SqlConnection database, string login, byte[]? loginSid, bool entra, CancellationToken cancellationToken)
    {
        if (entra)
        {
            await ExecuteAsync(database, "IF USER_ID(@login) IS NULL BEGIN DECLARE @sql nvarchar(max) = N'CREATE USER ' + QUOTENAME(@login) + N' FROM EXTERNAL PROVIDER'; EXEC (@sql); END", cancellationToken, ("@login", login));
            return;
        }

        await using var command = Command(
            database,
            """
            DECLARE @sql nvarchar(max) = CASE
                WHEN USER_ID(@login) IS NULL THEN N'CREATE USER ' + QUOTENAME(@login) + N' FOR LOGIN ' + QUOTENAME(@login)
                WHEN (SELECT [sid] FROM sys.database_principals WHERE [name] = @login) <> @sid THEN N'ALTER USER ' + QUOTENAME(@login) + N' WITH LOGIN = ' + QUOTENAME(@login)
                ELSE N'' END;
            EXEC (@sql);
            """,
            ("@login", login));
        command.Parameters.Add(Sid(loginSid));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// In the audit database the login may only add and read entries: it leaves every role, loses any other
    /// permission, may not own the database, and is denied UPDATE, DELETE and ALTER on the audit table. (CONTROL is
    /// not denied: denying it would deny INSERT and SELECT too.)
    /// </summary>
    private static async Task LimitAuditUserAsync(SqlConnection database, string login, byte[]? loginSid, CancellationToken cancellationToken)
    {
        await using var command = Command(
            database,
            """
            DECLARE @statement nvarchar(max) = N'';
            IF (SELECT [owner_sid] FROM sys.databases WHERE [name] = DB_NAME()) = @sid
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
            ("@login", login));
        command.Parameters.Add(Sid(loginSid));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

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

    private static SqlParameter Sid(byte[]? sid) => new("@sid", System.Data.SqlDbType.VarBinary, 85) { Value = (object?)sid ?? DBNull.Value };
}
