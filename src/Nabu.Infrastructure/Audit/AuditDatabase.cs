using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Nabu.Infrastructure.Audit;

/// <summary>
/// ADR 0023: checks at start-up that the audit database is ready and that the application cannot change it. The
/// server refuses to start otherwise, so a misconfigured install never runs with an audit log it could rewrite. A
/// testing environment may switch the log off (<see cref="AuditOptions.Enabled"/>); Production may not.
/// </summary>
public sealed class AuditDatabase(IServiceScopeFactory scopes, IOptions<AuditOptions> options, IHostEnvironment environment, ILogger<AuditDatabase> logger)
{
    public const string ProvisionHint = "Run \"dotnet Nabu.Web.dll db provision\" with ConnectionStrings:Admin set (Docker Compose runs it for you), see docs/upgrading.md.";

    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            if (environment.IsProduction())
            {
                throw new InvalidOperationException(
                    "Audit:Enabled is false, which switches off the audit log (ADM-04). Only a testing environment may do that: "
                    + "set Audit__Enabled to true, or run with ASPNETCORE_ENVIRONMENT set to Testing.");
            }

            logger.LogWarning("The audit log is switched off (Audit:Enabled is false) in the {Environment} environment: nothing is being audited.", environment.EnvironmentName);
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        IReadOnlyList<string> pending;
        try
        {
            pending = [.. await audit.Database.GetPendingMigrationsAsync(cancellationToken)];
        }
        catch (SqlException ex)
        {
            throw new InvalidOperationException($"The audit database (ConnectionStrings:Audit) cannot be reached ({ex.Number}: {ex.Message}). {ProvisionHint}", ex);
        }

        if (pending.Count > 0)
        {
            throw new InvalidOperationException($"The audit database needs updating ({string.Join(", ", pending)}). {ProvisionHint}");
        }

        var rights = await audit.Database.SqlQueryRaw<AuditRights>(
            """
            SELECT
                CAST(ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0) AS bit) AS [SysAdmin],
                CAST(ISNULL(IS_MEMBER('db_owner'), 0) AS bit) AS [DbOwner],
                CAST(ISNULL(HAS_PERMS_BY_NAME('dbo.AuditEntries', 'OBJECT', 'INSERT'), 0) AS bit) AS [CanInsert],
                CAST(ISNULL(HAS_PERMS_BY_NAME('dbo.AuditEntries', 'OBJECT', 'SELECT'), 0) AS bit) AS [CanSelect],
                CAST(ISNULL(HAS_PERMS_BY_NAME('dbo.AuditEntries', 'OBJECT', 'UPDATE'), 0) AS bit) AS [CanUpdate],
                CAST(ISNULL(HAS_PERMS_BY_NAME('dbo.AuditEntries', 'OBJECT', 'DELETE'), 0) AS bit) AS [CanDelete],
                CAST(ISNULL(HAS_PERMS_BY_NAME('dbo.AuditEntries', 'OBJECT', 'ALTER'), 0) AS bit) AS [CanAlter],
                CAST(ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER'), 0) AS bit) AS [CanAlterDatabase]
            """).SingleAsync(cancellationToken);

        if (rights.SysAdmin || rights.DbOwner || rights.CanUpdate || rights.CanDelete || rights.CanAlter || rights.CanAlterDatabase)
        {
            throw new InvalidOperationException(
                "ConnectionStrings:Audit signs in with a login that could change or delete audit entries (ADM-04). Use Nabu's own "
                + $"login, which may only add and read them, not an administrator. {ProvisionHint}");
        }

        if (!rights.CanInsert || !rights.CanSelect)
        {
            throw new InvalidOperationException($"ConnectionStrings:Audit cannot add or read audit entries. {ProvisionHint}");
        }

        logger.LogInformation("The audit database is ready; this server can add and read audit entries but not change them.");
    }

    /// <summary>Readiness (DEP-07): the audit database answers.</summary>
    public async Task<bool> CanConnectAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database.CanConnectAsync(cancellationToken);
    }

    private sealed record AuditRights(bool SysAdmin, bool DbOwner, bool CanInsert, bool CanSelect, bool CanUpdate, bool CanDelete, bool CanAlter, bool CanAlterDatabase);
}
