namespace Nabu.Core.Events;

/// <summary>
/// NFR-08: background work that had failed for good was put back in the queue to be tried again: by an Owner or Admin
/// of its workspace (Try again on the dashboard), or by the server's operator (<c>jobs retry</c>, with no actor).
/// <see cref="JobType"/> is the job's stable type name, such as <c>recording.generate</c>.
/// </summary>
[EventName("job.retried")]
public sealed record JobRetried(Guid JobId, string JobType) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Job", JobId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["type"] = JobType };
}
