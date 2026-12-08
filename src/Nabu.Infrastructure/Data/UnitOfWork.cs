using Microsoft.EntityFrameworkCore;

namespace Nabu.Infrastructure.Data;

/// <summary>Transactions for commands that write with set-based statements as well as tracked changes.</summary>
internal static class UnitOfWork
{
    /// <summary>
    /// Runs <paramref name="work"/> and then saves the tracked changes (such as staged domain events, ADR 0022) in one
    /// transaction, retried as a whole on transient errors. Tracked changes are accepted only once it commits, so a
    /// retry writes them again rather than losing them.
    /// </summary>
    public static async Task<T> InTransactionAsync<T>(this NabuDbContext db, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var value = await work(ct);
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            await transaction.CommitAsync(ct);
            return value;
        }, cancellationToken);
        db.ChangeTracker.AcceptAllChanges();
        return result;
    }
}
