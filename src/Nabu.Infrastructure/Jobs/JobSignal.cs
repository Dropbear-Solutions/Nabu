using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nabu.Core.Jobs;

namespace Nabu.Infrastructure.Jobs;

/// <summary>Wakes idle workers as soon as a job is saved in this process, instead of waiting for the next poll.</summary>
public sealed class JobSignal : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(0, 64);

    public void Notify()
    {
        try
        {
            _semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // Plenty of wake-ups are already pending.
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _semaphore.WaitAsync(timeout, cancellationToken);

    public void Dispose() => _semaphore.Dispose();
}

/// <summary>Signals the workers after a save that added jobs.</summary>
internal sealed class JobSignalInterceptor(JobSignal signal) : SaveChangesInterceptor
{
    private readonly AsyncLocal<bool> _jobsAdded = new();

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        _jobsAdded.Value = eventData.Context?.ChangeTracker.Entries<Job>().Any(e => e.State == EntityState.Added) ?? false;
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        _jobsAdded.Value = eventData.Context?.ChangeTracker.Entries<Job>().Any(e => e.State == EntityState.Added) ?? false;
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        NotifyIfNeeded();
        return base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        NotifyIfNeeded();
        return base.SavedChanges(eventData, result);
    }

    private void NotifyIfNeeded()
    {
        if (_jobsAdded.Value)
        {
            _jobsAdded.Value = false;
            signal.Notify();
        }
    }
}
