namespace Nabu.Core.Events;

/// <summary>Where a new guide came from.</summary>
public static class GuideSources
{
    public const string Recording = "recording";
    public const string Editor = "editor";

    /// <summary>EXP-10: imported from another tool's export (a Scribe PDF or Word document).</summary>
    public const string Import = "import";
}

[EventName("guide.created")]
public sealed record GuideCreated(Guid GuideId, string Title, string Source) : DomainEvent;

/// <summary>EDT-04: the guide's own fields changed. <see cref="Fields"/> names them (<c>title</c>, <c>description</c>).</summary>
[EventName("guide.updated")]
public sealed record GuideUpdated(Guid GuideId, string Title, IReadOnlyList<string> Fields) : DomainEvent;

[EventName("guide.status_changed")]
public sealed record GuideStatusChanged(Guid GuideId, string Title, string PreviousStatus, string Status) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["previousStatus"] = PreviousStatus, ["status"] = Status };
}

/// <summary>
/// EXT-03 (ADR 0065): the guide's steps changed, and its editing has been quiet for a while: raised with the automatic
/// version that keeps them (EDT-12, ADR 0057), so a burst of edits is announced once. Webhooks send it as
/// <c>guide.updated</c>.
/// </summary>
[EventName("guide.content_changed")]
public sealed record GuideContentChanged(Guid GuideId, string Title, int VersionNumber) : DomainEvent;

/// <summary>A guide became Published (EXT-03 names this event).</summary>
[EventName("guide.published")]
public sealed record GuidePublished(Guid GuideId, string Title) : DomainEvent;

/// <summary>EDT-12 (ADR 0057): a guide was put back as one of its versions; <see cref="BeforeNumber"/> keeps how it was.</summary>
[EventName("guide.version_restored")]
public sealed record GuideVersionRestored(Guid GuideId, string Title, int Number, int? BeforeNumber) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["version"] = Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>EDT-12: someone kept the guide as it is as a version, with a name or (null) without one.</summary>
[EventName("guide.version_saved")]
public sealed record GuideVersionSaved(Guid GuideId, string Title, int Number, string? Name) : DomainEvent;

/// <summary>COL-04 (ADR 0058): someone sent version <see cref="Number"/> of a guide to the named reviewers.</summary>
[EventName("guide.review_requested")]
public sealed record GuideReviewRequested(Guid GuideId, string Title, Guid ReviewId, int Number, IReadOnlyList<Guid> ReviewerIds) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["version"] = Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["reviewers"] = ReviewerIds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// COL-04: a reviewer approved the version under review or asked for changes. <see cref="Published"/> is true for the
/// approval that published it.
/// </summary>
[EventName("guide.review_decided")]
public sealed record GuideReviewDecided(Guid GuideId, string Title, Guid ReviewId, int Number, string Decision, bool Published, Guid? RequestedById) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["version"] = Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["decision"] = Decision,
        ["published"] = Published ? "true" : "false",
    };
}

/// <summary>COL-04: someone who edits the guide took its review back.</summary>
[EventName("guide.review_withdrawn")]
public sealed record GuideReviewWithdrawn(Guid GuideId, string Title, Guid ReviewId, int Number) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["version"] = Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

[EventName("guide.deleted")]
public sealed record GuideDeleted(Guid GuideId, string Title) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, Title);
}

/// <summary>Which parts of a step changed.</summary>
public static class StepFields
{
    public const string Text = "text";
    public const string Layers = "layers";
    public const string Image = "image";

    /// <summary>EDT-07: a callout's style.</summary>
    public const string Style = "style";
}

[EventName("step.added")]
public sealed record StepAdded(Guid GuideId, Guid StepId) : DomainEvent;

/// <summary>EDT-01 and IMG-01 to IMG-03: a step's text, layers or image changed.</summary>
[EventName("step.edited")]
public sealed record StepEdited(Guid GuideId, Guid StepId, IReadOnlyList<string> Fields) : DomainEvent;

[EventName("step.deleted")]
public sealed record StepDeleted(Guid GuideId, Guid StepId) : DomainEvent;

[EventName("step.restored")]
public sealed record StepRestored(Guid GuideId, Guid StepId) : DomainEvent;

[EventName("steps.reordered")]
public sealed record StepsReordered(Guid GuideId) : DomainEvent;

/// <summary>
/// PRV-07 (ADR 0043): someone ended the redaction review of a guide's screenshots. What is blurred in them is drawn
/// into them for good, and the workspace keeps the originals for its Owners and Admins or not at all. Audited.
/// </summary>
[EventName("redaction.review_finished")]
public sealed record RedactionReviewFinished(Guid GuideId, string GuideTitle, int Steps) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, GuideTitle);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["steps"] = Steps.ToString(System.Globalization.CultureInfo.InvariantCulture) };
}

/// <summary>
/// PRV-07 (ADR 0043): an Owner or Admin of the workspace opened a step's stored screenshot, without its blurs and
/// redactions. Audited: it is the one way to see what they hide.
/// </summary>
[EventName("image.original_viewed")]
public sealed record StepOriginalViewed(Guid GuideId, string GuideTitle, Guid StepId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Guide", GuideId, GuideTitle);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["stepId"] = StepId.ToString() };
}
