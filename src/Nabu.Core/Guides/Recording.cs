namespace Nabu.Core.Guides;

public enum RecordingStatus
{
    /// <summary>The extension is uploading steps (CAP-08).</summary>
    Uploading = 0,

    /// <summary>All steps arrived and the guide was generated.</summary>
    Complete = 1,

    /// <summary>Generation failed; <see cref="Recording.FailureReason"/> says why.</summary>
    Failed = 2,

    /// <summary>The upload is finished and a job is generating the guide (GEN-01).</summary>
    Generating = 3,
}

/// <summary>
/// What made a recording (ADR 0045). Stored as numbers: never renumber. The browser extension records web pages; the
/// Windows desktop recorder (v1.0, WP-18) is reserved and refused until the server supports it.
/// </summary>
public enum RecordingSource
{
    /// <summary>The browser extension (CAP-01 to CAP-26).</summary>
    Browser = 0,

    /// <summary>Reserved for the desktop recorder (DSK-01): the API refuses it for now.</summary>
    Desktop = 1,
}

/// <summary>CAP-08: one upload session from the browser extension; generation turns it into a guide (GEN-01).</summary>
public sealed class Recording
{
    public const int FailureReasonMaxLength = 500;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public Guid UserId { get; set; }

    /// <summary>ADR 0045: what made the recording. Recordings from v0.1 extensions are <see cref="RecordingSource.Browser"/>.</summary>
    public RecordingSource Source { get; set; }

    /// <summary>
    /// ADR 0045: the id the client gave the recording when it started it (recording API v1.1), so that starting again
    /// after a lost answer returns the same recording. Unique per person; null for v0.1 clients.
    /// </summary>
    public Guid? ClientId { get; set; }

    public RecordingStatus Status { get; set; } = RecordingStatus.Uploading;

    public DateTime StartedUtc { get; set; }

    /// <summary>When the extension finished uploading.</summary>
    public DateTime? CompletedUtc { get; set; }

    /// <summary>The guide generated from this recording.</summary>
    public Guid? GuideId { get; set; }

    /// <summary>Why generation failed, safe to show to the person who recorded.</summary>
    public string? FailureReason { get; set; }
}

/// <summary>
/// One captured event as the extension uploaded it, kept until generation so that retried uploads are idempotent
/// and generation can be re-run. Sequence numbers come from the extension: in recording API v1.1 (ADR 0045) the
/// event also has the id the client gave it when it was captured, and its sequence is the order the client sent.
/// </summary>
public sealed class RecordingEvent
{
    public const int EventJsonMaxLength = 16_000;

    public Guid RecordingId { get; set; }

    /// <summary>The event's place in the recording: v0.1 numbers events 1..n at upload; v1.1 sends the order it captured them in.</summary>
    public int Sequence { get; set; }

    /// <summary>ADR 0045: the id the client gave the step when it captured it; uploads are idempotent per id. Null for v0.1 uploads.</summary>
    public Guid? ClientId { get; set; }

    public string EventJson { get; set; } = string.Empty;

    public string? ImageBlobKey { get; set; }

    public int? ImageWidth { get; set; }

    public int? ImageHeight { get; set; }

    /// <summary>
    /// NFR-07 (ADR 0045): the size of a screenshot the client sends in chunks, as it announced it with the step. Kept
    /// once the screenshot is complete, so that sending the step again with the same size keeps it.
    /// </summary>
    public long? ImageUploadBytes { get; set; }

    /// <summary>NFR-07: how many bytes of that screenshot have arrived, in order. The upload resumes from here.</summary>
    public long? ImageReceivedBytes { get; set; }

    public DateTime ReceivedUtc { get; set; }
}
