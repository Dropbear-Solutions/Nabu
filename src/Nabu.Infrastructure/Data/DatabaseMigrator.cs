using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Nabu.Infrastructure.Data;

/// <summary>
/// DEP-05: applies EF Core migrations, waiting for SQL Server to accept connections first, then creates the
/// full-text indexes for library search where the server supports them (LIB-02).
/// </summary>
public sealed class DatabaseMigrator(IServiceScopeFactory scopeFactory, FullTextSearch fullText, IOptions<DatabaseOptions> options, ILogger<DatabaseMigrator> logger)
{
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + options.Value.StartupConnectTimeout;
        var attempt = 0;
        while (true)
        {
            attempt++;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
                var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
                if (pending.Count == 0)
                {
                    logger.LogInformation("Database schema is up to date.");
                }
                else
                {
                    logger.LogInformation("Applying {Count} database migration(s): {Migrations}", pending.Count, string.Join(", ", pending));
                    await db.Database.MigrateAsync(cancellationToken);
                    logger.LogInformation("Database migrations applied.");
                }

                await fullText.EnsureIndexesAsync(db, cancellationToken);
                return;
            }
            catch (SqlException ex) when (DateTime.UtcNow < deadline && IsTransient(ex))
            {
                logger.LogWarning("SQL Server is not ready yet (attempt {Attempt}, error {Number}); retrying.", attempt, ex.Number);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, 2 * attempt)), cancellationToken);
            }
        }
    }

    // Connection failures while the server is still starting up, plus "database is starting up / login failed for the
    // new database" errors that SQL Server returns for a short time after the container reports healthy.
    private static bool IsTransient(SqlException ex) =>
        ex.Number is -2 or 0 or 2 or 53 or 121 or 233 or 4060 or 10054 or 10060 or 18456 or 40613 or 1205;
}
