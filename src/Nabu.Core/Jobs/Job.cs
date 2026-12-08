namespace Nabu.Core.Jobs;

public enum JobStatus
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,

    /// <summary>All attempts failed; the job is kept for inspection and never retried automatically.</summary>
    Failed = 3,
}

/// <summary>
/// A unit of background work in the <c>Jobs</c> queue table (thumbnails, guide generation, exports, email).
/// Rows are claimed with <c>UPDLOCK, READPAST</c>, so any number of workers can poll the table safely.
/// </summary>
public sealed class Job
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary>The payload's <see cref="IJobPayload.JobType"/>, used to find the handler.</summary>
    public string Type { get; set; } = string.Empty;

    public string PayloadJson { get; set; } = "{}";

    /// <summary>True when <see cref="PayloadJson"/> is encrypted with Data Protection (sensitive payloads such as email).</summary>
    public bool PayloadProtected { get; set; }

    public JobStatus Status { get; set; } = JobStatus.Pending;

    public int Attempts { get; set; }

    public int MaxAttempts { get; set; } = 5;

    public DateTime RunAfterUtc { get; set; }

    /// <summary>Lease: while in the future, the worker that claimed the job owns it. An expired lease is reclaimed.</summary>
    public DateTime? LockedUntilUtc { get; set; }

    public string? LockedBy { get; set; }

    /// <summary>Exception type and message of the last failure. Never contains payloads or message bodies.</summary>
    public string? LastError { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime? CompletedUtc { get; set; }
}
