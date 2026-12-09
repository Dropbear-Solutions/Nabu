namespace Nabu.Core.Guides;

/// <summary>What the person did in a step (GEN-02 chooses the sentence from this).</summary>
public enum StepActionType
{
    Click = 0,
    Type = 1,
    Navigate = 2,
    Select = 3,

    /// <summary>EDT-03: written by hand in the editor.</summary>
    Manual = 4,

    /// <summary>CAP-26: a keyboard shortcut, such as "Press Ctrl+S".</summary>
    KeyPress = 5,

    /// <summary>CAP-11: moving to another tab or window of the browser.</summary>
    SwitchTab = 6,

    /// <summary>CAP-12: a screenshot the person asked for while recording; its text is for them to write.</summary>
    Screenshot = 7,

    /// <summary>
    /// DSK-07 (ADR 0068): the person used an app the desktop recorder must not capture, such as a password manager
    /// ("Used <b>KeePassXC</b>"). It never has a screenshot.
    /// </summary>
    UsedApp = 8,
}

/// <summary>
/// GEN-06, EDT-07 and EDT-08 (ADR 0033): what a row of a guide is. Stored as numbers: never renumber. Only
/// <see cref="Step"/> rows are numbered (<see cref="StepNumbers"/>).
/// </summary>
public enum StepKind
{
    /// <summary>An instruction, usually with a screenshot; steps are numbered.</summary>
    Step = 0,

    /// <summary>A heading that starts a group of steps (by page or app, GEN-06); its text is the instruction, it has no image or number.</summary>
    Section = 1,

    /// <summary>
    /// EDT-07: a box between steps that readers should not miss (a tip, a note, a warning); its text is the
    /// instruction, its look is <see cref="Step.CalloutStyle"/>, and it has no image or number.
    /// </summary>
    Callout = 2,
}

/// <summary>EDT-07: what a callout is for, which sets its colour, icon and label. Stored as numbers: never renumber.</summary>
public enum CalloutStyle
{
    /// <summary>A shortcut or a good way of doing it.</summary>
    Tip = 0,

    /// <summary>Something worth knowing.</summary>
    Note = 1,

    /// <summary>Something that can go wrong.</summary>
    Warning = 2,

    /// <summary>Something that does harm or cannot be undone.</summary>
    Danger = 3,
}

/// <summary>One step of a guide: an instruction and, usually, a screenshot.</summary>
public sealed class Step
{
    public const int InstructionMaxLength = 10_000;
    public const int PageUrlMaxLength = 2048;
    public const int PageTitleMaxLength = 512;
    public const int TypedValueMaxLength = 1000;
    public const int TargetJsonMaxLength = 8000;
    public const int ViewJsonMaxLength = 64_000;

    /// <summary>GEN-06: the longest title of a section heading (page titles are cut to it).</summary>
    public const int SectionTitleMaxLength = 200;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid GuideId { get; set; }

    /// <summary>Position in the guide; steps are shown in ascending order.</summary>
    public int SortOrder { get; set; }

    public StepActionType ActionType { get; set; }

    /// <summary>GEN-06 and EDT-07: a step, a section heading or a callout (ADR 0033).</summary>
    public StepKind Kind { get; set; }

    /// <summary>EDT-07: how a callout looks; null for steps and headings.</summary>
    public CalloutStyle? CalloutStyle { get; set; }

    /// <summary>EDT-01: sanitised HTML.</summary>
    public string InstructionHtml { get; set; } = string.Empty;

    /// <summary>Plain text of <see cref="InstructionHtml"/>, for search and Markdown.</summary>
    public string InstructionText { get; set; } = string.Empty;

    /// <summary>
    /// What was clicked, as captured by the extension: tag, role, label, text, selector, bounding box and device
    /// pixel ratio (JSON). Never contains a typed value.
    /// </summary>
    public string? TargetJson { get; set; }

    public string? PageUrl { get; set; }

    /// <summary>
    /// GUI-01: the host of <see cref="PageUrl"/> in lower case, computed by the database (<see cref="StepPageHost"/>), so
    /// the extension's side panel finds a guide on any site one of its steps was recorded on, not only its first.
    /// </summary>
    public string? PageHost { get; private set; }

    public string? PageTitle { get; set; }

    /// <summary>The text typed in a Type step. PRV-01: never set for password or one-time-code fields.</summary>
    public string? TypedValue { get; set; }

    /// <summary>
    /// The screenshot (lossless WebP): the original until its blurs and redactions are flattened into it (PRV-07, ADR
    /// 0043), when <see cref="OriginalBlobKey"/> may keep the original. Only the workspace's Owners and Admins receive it
    /// as stored; everyone else gets renditions with the blurs baked in. A content
    /// address, <c>sha256/{hash}.webp</c> (ADR 0027), shared by every step that shows the same picture; steps saved
    /// before v0.5 keep their old <c>guides/{guideId}/{random}.webp</c> key until the re-key job moves them.
    /// </summary>
    public string? ImageBlobKey { get; set; }

    public int? ImageWidth { get; set; }

    public int? ImageHeight { get; set; }

    /// <summary>IMG-08: highlight, crop and blur as JSON layers over the original (see <see cref="StepView"/>).</summary>
    public string? ViewJson { get; set; }

    /// <summary>
    /// What the step's image looks like: a hash of <see cref="ImageBlobKey"/> and <see cref="ViewJson"/>, computed by
    /// the database (see <see cref="ImageSource"/>), so no code path can change the image or its layers without
    /// changing it. Renditions are stored by this hash (ADR 0028); null without an image.
    /// </summary>
    public byte[]? ImageSourceHash { get; private set; }

    /// <summary>
    /// PRV-07 (ADR 0043): when the review of the image's blurs and redactions last ended and they were flattened into
    /// <see cref="ImageBlobKey"/>. Null while the image is still the unredacted original, with its blurs as layers.
    /// </summary>
    public DateTime? ImageFlattenedUtc { get; set; }

    /// <summary>
    /// PRV-07 (ADR 0043): when the review of what is blurred in the image ends and it is flattened, if nobody ends it
    /// sooner (Finish review, or publishing the guide); null when nothing is waiting for review.
    /// </summary>
    public DateTime? FlattenDueUtc { get; set; }

    /// <summary>
    /// PRV-07 (ADR 0043): the unredacted screenshot, once <see cref="ImageBlobKey"/> holds the flattened image and the
    /// workspace keeps originals for its Owners and Admins. Null while the image has not been flattened (it is then
    /// the original itself), and when the workspace keeps no originals.
    /// </summary>
    public string? OriginalBlobKey { get; set; }

    /// <summary>GEN-02: the generator could not name the target, so the text needs a human look.</summary>
    public bool NeedsReview { get; set; }

    /// <summary>
    /// EDT-11 (ADR 0077): the guide this row was copied from by "Insert steps from another guide", or null for a row
    /// written, recorded or imported here. Not a foreign key: the source guide may be deleted and purged, and the copy
    /// still says where it came from. Only its editors see it, and only the title of a guide they can read.
    /// </summary>
    public Guid? SourceGuideId { get; set; }

    /// <summary>EDT-11: the row of <see cref="SourceGuideId"/> this row was copied from.</summary>
    public Guid? SourceStepId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>
    /// EDT-02: when the step was deleted. A deleted step is hidden everywhere (a global query filter) but kept for a
    /// while so the editor can undo the delete; <c>PurgeDeletedStepJob</c> removes it and its images afterwards.
    /// </summary>
    public DateTime? DeletedUtc { get; set; }

    /// <summary>EDT-05: optimistic concurrency per step, so autosaves of different steps never conflict.</summary>
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>EDT-11 (ADR 0077): the guide and the row of it that a row was copied from.</summary>
public sealed record StepSource(Guid GuideId, Guid StepId)
{
    /// <summary>Where <paramref name="step"/> was copied from; null when it was not copied from another guide.</summary>
    public static StepSource? Of(Step step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step is { SourceGuideId: { } guideId, SourceStepId: { } stepId } ? new StepSource(guideId, stepId) : null;
    }
}

/// <summary>GEN-06 (ADR 0033): how the rows of a guide are numbered.</summary>
public static class StepNumbers
{
    /// <summary>
    /// The number of each row, in order: steps are numbered 1, 2, 3 and on, straight through the sections; a section
    /// heading (and any other kind of row) has none. The viewer, the editor, the API and the exports all number with it.
    /// </summary>
    public static IReadOnlyList<int?> Of(IEnumerable<StepKind> kinds)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var number = 0;
        return [.. kinds.Select(kind => kind == StepKind.Step ? ++number : (int?)null)];
    }
}

/// <summary>GUI-01: the host of a step's page, as the database works it out from <see cref="Step.PageUrl"/>.</summary>
public static class StepPageHost
{
    /// <summary>The longest host name DNS allows.</summary>
    public const int MaxLength = 253;

    /// <summary>
    /// The SQL that computes <see cref="Step.PageHost"/>: what follows <c>://</c> up to the first <c>/</c>, <c>:</c>,
    /// <c>?</c> or <c>#</c>, in lower case; null without an address. <see cref="Of"/> is the same function in .NET; a
    /// test keeps them equal.
    /// </summary>
    public const string ComputedColumnSql =
        "CASE WHEN CHARINDEX(N'://', [PageUrl]) > 0 THEN CAST(LOWER(LEFT(SUBSTRING([PageUrl], CHARINDEX(N'://', [PageUrl]) + 3, 2048), "
        + "PATINDEX(N'%[:/?#]%', SUBSTRING([PageUrl], CHARINDEX(N'://', [PageUrl]) + 3, 2048) + N'/') - 1)) AS nvarchar(253)) END";

    /// <summary>What <see cref="ComputedColumnSql"/> gives for <paramref name="pageUrl"/>.</summary>
    public static string? Of(string? pageUrl)
    {
        var start = pageUrl?.IndexOf("://", StringComparison.Ordinal) ?? -1;
        if (start < 0)
        {
            return null;
        }

        var rest = pageUrl![(start + 3)..];
        var end = rest.IndexOfAny([':', '/', '?', '#']);
        var host = (end < 0 ? rest : rest[..end]).ToLowerInvariant();
        return host.Length > MaxLength ? host[..MaxLength] : host;
    }
}

/// <summary>ADR 0028: identifies what a step's image looks like, so renditions can be shared and checked.</summary>
public static class ImageSource
{
    /// <summary>
    /// The SQL that computes <see cref="Step.ImageSourceHash"/>: SHA-256 of the UTF-16 text
    /// <c>{key}\n{view JSON}</c>. <see cref="Hash"/> is the same function in .NET; a test keeps them equal.
    /// </summary>
    public const string ComputedColumnSql =
        "CASE WHEN [ImageBlobKey] IS NULL THEN NULL ELSE CAST(HASHBYTES('SHA2_256', [ImageBlobKey] + NCHAR(10) + ISNULL([ViewJson], N'')) AS binary(32)) END";

    public static byte[] Hash(string imageBlobKey, string? viewJson)
    {
        ArgumentNullException.ThrowIfNull(imageBlobKey);
        return System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.Unicode.GetBytes(imageBlobKey + "\n" + (viewJson ?? string.Empty)));
    }
}
