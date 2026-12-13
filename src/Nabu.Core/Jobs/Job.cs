namespace Nabu.Core.Jobs;

public enum JobStatus
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,

    /// <summary>
    /// All attempts failed; the job is kept for inspection. It runs again only when someone puts it back: the operator
    /// (<c>jobs retry</c>), or an Owner or Admin of its workspace (Try again on the dashboard). Undelivered domain
    /// events are the exception: the outbox puts their delivery back by itself after a while (ADR 0022).
    /// </summary>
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

    /// <summary>When the job succeeded, or when it failed for good.</summary>
    public DateTime? CompletedUtc { get; set; }

    /// <summary>
    /// NFR-08: the workspace the work is for (a guide's generation, an export), so that its Owners and Admins see it on
    /// their dashboard if it fails for good, and can try it again. Null for the server's own work (email, digests,
    /// housekeeping) and for jobs queued before the column existed: only the operator sees those.
    /// </summary>
    public Guid? WorkspaceId { get; set; }
}
