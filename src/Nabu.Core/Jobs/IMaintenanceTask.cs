namespace Nabu.Core.Jobs;

/// <summary>
/// Housekeeping that runs about once an hour on one worker loop (for example pruning expired sign-in tokens).
/// Implementations are resolved in their own scope and must be safe to run on several servers at once.
/// </summary>
public interface IMaintenanceTask
{
    Task RunAsync(CancellationToken cancellationToken);
}
