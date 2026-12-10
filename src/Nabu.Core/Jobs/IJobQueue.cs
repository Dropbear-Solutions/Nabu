namespace Nabu.Core.Jobs;

/// <summary>A job payload. Each payload type has one handler and a stable type name stored in the queue.</summary>
public interface IJobPayload
{
    /// <summary>Stable name stored in <see cref="Job.Type"/>. Never rename once released.</summary>
    static abstract string JobType { get; }

    /// <summary>Sensitive payloads are encrypted in the table and erased once the job succeeds.</summary>
    static virtual bool IsSensitive => false;

    /// <summary>How many times the job is attempted before it is marked <see cref="JobStatus.Failed"/>.</summary>
    static virtual int MaxAttempts => 5;
}

public interface IJobHandler<in TPayload>
    where TPayload : IJobPayload
{
    Task HandleAsync(TPayload payload, JobContext context, CancellationToken cancellationToken);
}

public sealed record JobContext(Guid JobId, int Attempt)
{
    /// <summary>The job's <see cref="Job.WorkspaceId"/>, for a job that queues its own next run.</summary>
    public Guid? WorkspaceId { get; init; }
}

/// <summary>
/// Adds jobs to the queue. <see cref="Enqueue{TPayload}"/> only stages the job in the current unit of work, so it is
/// saved atomically with the caller's other changes when the caller saves.
/// </summary>
public interface IJobQueue
{
    /// <param name="payload">What to do.</param>
    /// <param name="runAfterUtc">Not before this time; now when null.</param>
    /// <param name="workspaceId">
    /// NFR-08: the workspace the work is for, when its Owners and Admins should see it fail and be able to try it again
    /// (<see cref="Job.WorkspaceId"/>). Null for the server's own work.
    /// </param>
    Job Enqueue<TPayload>(TPayload payload, DateTime? runAfterUtc = null, Guid? workspaceId = null)
        where TPayload : IJobPayload;
}
