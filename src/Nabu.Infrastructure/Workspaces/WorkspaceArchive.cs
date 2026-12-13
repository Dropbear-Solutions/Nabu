using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nabu.Core.Guides;
using Nabu.Core.Pages;
using Nabu.Core.Permissions;
using Nabu.Core.Privacy;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Recordings;

namespace Nabu.Infrastructure.Workspaces;

/// <summary>
/// EXP-08 (ADR 0051): the workspace file, schema version 2. A zip archive holding <c>workspace.json</c> (the workspace,
/// its people, teams, tags and folders), one <c>guides/NNNNN.json</c> per guide (its steps with their editing layers,
/// grants and comments), one <c>pages/NNNNN.json</c> per page (its blocks; version 2, ADR 0059) and <c>files/</c>
/// (screenshots, kept originals, the pages' images, videos and files, and the logo, decrypted). Unlike the guide file
/// (EXP-09) it keeps everything needed to carry on editing: layers, originals, permissions and conversations. IDs are
/// those of the server it came from; people are matched by email address. Version 1 files (no pages) are still read.
/// </summary>
public static partial class WorkspaceArchive
{
    public const string Format = "nabu.workspace";
    public const int SchemaVersion = 2;
    public const string ManifestEntry = "workspace.json";
    public const string FileExtension = ".nabu-workspace.zip";

    /// <summary>The largest <c>workspace.json</c> read: people, teams, tags and folders, never guides.</summary>
    public const long MaxManifestBytes = 64L * 1024 * 1024;

    /// <summary>The largest guide entry read: 500 steps whose layers are all at their limit stay well below it.</summary>
    public const long MaxGuideBytes = 64L * 1024 * 1024;

    /// <summary>The largest file read: as large as a screenshot may be when it is recorded.</summary>
    public const long MaxFileBytes = RecordingService.MaxImageBytes;

    /// <summary>The most guides one file may hold.</summary>
    public const int MaxGuides = 200_000;

    /// <summary>The largest page entry read: 200 blocks of text at their limit stay well below it.</summary>
    public const long MaxPageBytes = 32L * 1024 * 1024;

    /// <summary>The most pages one file may hold.</summary>
    public const int MaxPages = 200_000;

    /// <summary>
    /// camelCase names and enum values, nulls left out; read strictly: an enum given as a number, a missing required
    /// property or a null where none is allowed makes the file unreadable rather than half read.
    /// </summary>
    internal static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public static string GuidePath(int number) => $"guides/{number:D5}.json";

    public static string PagePath(int number) => $"pages/{number:D5}.json";

    /// <summary>The path a stored file is written at: its storage key with <c>/</c> made <c>-</c>.</summary>
    public static string FilePath(string blobKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(blobKey);
        return "files/" + blobKey.Replace('/', '-');
    }

    public static bool IsGuidePath(string? path) => path is not null && GuidePathPattern().IsMatch(path);

    public static bool IsPagePath(string? path) => path is not null && PagePathPattern().IsMatch(path);

    public static bool IsFilePath(string? path) => path is not null && !path.Contains("..", StringComparison.Ordinal) && FilePathPattern().IsMatch(path);

    [GeneratedRegex("^guides/[0-9]{1,7}\\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex GuidePathPattern();

    [GeneratedRegex("^files/[a-z0-9][a-z0-9_.-]{0,250}$", RegexOptions.CultureInvariant)]
    private static partial Regex FilePathPattern();

    [GeneratedRegex("^pages/[0-9]{1,7}\\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex PagePathPattern();
}

/// <summary>EXP-08: <c>workspace.json</c>.</summary>
public sealed class WorkspaceManifest
{
    public required string Format { get; init; }

    public required int SchemaVersion { get; init; }

    public required string Generator { get; init; }

    public required DateTime ExportedUtc { get; init; }

    public required WorkspaceRecord Workspace { get; init; }

    /// <summary>Everyone the file refers to (members, owners, authors, people mentioned), by their ID in the file.</summary>
    public IReadOnlyList<PersonRecord> People { get; init; } = [];

    public IReadOnlyList<MemberRecord> Members { get; init; } = [];

    public IReadOnlyList<TeamRecord> Teams { get; init; } = [];

    public IReadOnlyList<TagRecord> Tags { get; init; } = [];

    public IReadOnlyList<RedactionRuleRecord> RedactionRules { get; init; } = [];

    /// <summary>Every folder not in the trash, parents before their children.</summary>
    public IReadOnlyList<FolderRecord> Folders { get; init; } = [];

    /// <summary>The paths of the guide entries, such as <c>guides/00001.json</c>.</summary>
    public IReadOnlyList<string> Guides { get; init; } = [];

    /// <summary>Version 2: the paths of the page entries, such as <c>pages/00001.json</c>.</summary>
    public IReadOnlyList<string> Pages { get; init; } = [];
}

public sealed class WorkspaceRecord
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Slug { get; init; }

    public required DateTime CreatedUtc { get; init; }

    /// <summary>The logo's path in <c>files/</c>, when the workspace has one.</summary>
    public string? Logo { get; init; }

    public required WorkspaceSettingsRecord Settings { get; init; }
}

public sealed class WorkspaceSettingsRecord
{
    public LinkAccess DefaultLinkAccess { get; init; }

    public bool AllowPublicLinks { get; init; } = true;

    public bool AllowGuests { get; init; } = true;

    /// <summary>ADM-03 (ADR 0075): links anyone can open must have a password.</summary>
    public bool RequirePublicLinkPassword { get; init; }

    /// <summary>ADM-03 and SHR-05 (ADR 0075): the most days a link works; left out for no limit.</summary>
    public int? MaxLinkExpiryDays { get; init; }

    public int? TrashRetentionDays { get; init; }

    public bool AutoZoom { get; init; } = true;

    public bool RequireTwoFactor { get; init; }

    public OriginalsPolicy OriginalsPolicy { get; init; }

    public int RedactionReviewDays { get; init; } = Workspace.DefaultRedactionReviewDays;

    /// <summary>The detectors that run (PRV-03), as the workspace stores them; left out for the defaults.</summary>
    public JsonElement? Redaction { get; init; }

    /// <summary>SHR-06 (ADR 0060): the sites that may show the workspace's guides in a frame; left out when none.</summary>
    public IReadOnlyList<string>? EmbedSites { get; init; }

    /// <summary>BRD-02 (ADR 0061): the colour of the workspace's exports, <c>#rrggbb</c>; left out for Nabu's blue.</summary>
    public string? BrandColour { get; init; }

    /// <summary>BRD-02 (ADR 0061): the footer text of the workspace's exports; left out when there is none.</summary>
    public string? ExportFooter { get; init; }

    /// <summary>BRD-04 (ADR 0066): whether shared guides say "Made with Nabu"; files written before it say yes.</summary>
    public bool ShowNabuCredit { get; init; } = true;
}

/// <summary>A person, by the ID they have in the file. An erased person (ADM-09) has a name and no email address.</summary>
public sealed class PersonRecord
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Email { get; init; }
}

public sealed class MemberRecord
{
    public required Guid Person { get; init; }

    public required WorkspaceRole Role { get; init; }

    public required DateTime JoinedUtc { get; init; }

    /// <summary>USR-08: deactivated since then; left out while active.</summary>
    public DateTime? DeactivatedUtc { get; init; }
}

public sealed class TeamRecord
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required DateTime CreatedUtc { get; init; }

    public IReadOnlyList<Guid> Members { get; init; } = [];
}

public sealed class TagRecord
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Colour { get; init; }
}

public sealed class RedactionRuleRecord
{
    public required RedactionRuleKind Kind { get; init; }

    public required string Name { get; init; }

    public required string Value { get; init; }

    public bool Enabled { get; init; } = true;
}

public sealed class FolderRecord
{
    public required Guid Id { get; init; }

    public Guid? Parent { get; init; }

    public required string Name { get; init; }

    public FolderKind Kind { get; init; }

    /// <summary>The person whose personal space this is (personal folders only).</summary>
    public Guid? Owner { get; init; }

    public bool Restricted { get; init; }

    public int RequiredApprovals { get; init; }

    public required DateTime CreatedUtc { get; init; }

    public IReadOnlyList<Guid> Tags { get; init; } = [];

    public IReadOnlyList<GrantRecord> Grants { get; init; } = [];
}

/// <summary>Access given to a person or a team (exactly one of the two).</summary>
public sealed class GrantRecord
{
    public Guid? Person { get; init; }

    public Guid? Team { get; init; }

    public required AccessLevel Level { get; init; }
}

/// <summary>EXP-08: a guide entry, <c>guides/NNNNN.json</c>.</summary>
public sealed class GuideRecord
{
    public required Guid Id { get; init; }

    public required Guid Folder { get; init; }

    public required Guid Owner { get; init; }

    public required string Title { get; init; }

    public string DescriptionHtml { get; init; } = string.Empty;

    public GuideStatus Status { get; init; }

    /// <summary>L10N-03: the guide's language as a culture name; absent in archives written before v1.0, read as "en".</summary>
    public string? Language { get; init; }

    public string? SourceDomain { get; init; }

    /// <summary>LIB-05: the desktop app the guide was recorded in; absent from archives made before v1.0.</summary>
    public string? SourceApp { get; init; }

    public required DateTime CreatedUtc { get; init; }

    public required DateTime UpdatedUtc { get; init; }

    public IReadOnlyList<Guid> Tags { get; init; } = [];

    public IReadOnlyList<GrantRecord> Grants { get; init; } = [];

    public IReadOnlyList<StepRecord> Steps { get; init; } = [];

    /// <summary>Comments, each thread's first comment before its replies.</summary>
    public IReadOnlyList<CommentRecord> Comments { get; init; } = [];
}

public sealed class StepRecord
{
    public required Guid Id { get; init; }

    public StepKind Kind { get; init; }

    /// <summary>EDT-07: a callout's style; absent for steps and headings.</summary>
    public CalloutStyle? CalloutStyle { get; init; }

    public StepActionType Action { get; init; }

    /// <summary>The instruction as sanitised rich text; for a section heading, its title as one paragraph.</summary>
    public string InstructionHtml { get; init; } = string.Empty;

    public string? PageUrl { get; init; }

    public string? PageTitle { get; init; }

    public string? TypedValue { get; init; }

    /// <summary>What was clicked, as the recorder described it.</summary>
    public JsonElement? Target { get; init; }

    public ImageRecord? Image { get; init; }

    /// <summary>The editing layers (crop, highlight, blurs, redactions) drawn over <see cref="Image"/>.</summary>
    public JsonElement? View { get; init; }

    /// <summary>PRV-07: the path of the unredacted original kept for Owners and Admins, when there is one.</summary>
    public string? Original { get; init; }

    public bool NeedsReview { get; init; }

    /// <summary>PRV-07: when the redaction review ends and the blurs are flattened into the screenshot.</summary>
    public DateTime? FlattenDueUtc { get; init; }

    public DateTime? FlattenedUtc { get; init; }

    public required DateTime CreatedUtc { get; init; }

    public required DateTime UpdatedUtc { get; init; }
}

public sealed class ImageRecord
{
    public required string Path { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }
}

public sealed class CommentRecord
{
    public required Guid Id { get; init; }

    /// <summary>The thread's first comment, for a reply.</summary>
    public Guid? Thread { get; init; }

    public Guid? Step { get; init; }

    public required Guid Author { get; init; }

    /// <summary>The Markdown-lite text; left out for a deleted comment.</summary>
    public string? Body { get; init; }

    public required DateTime CreatedUtc { get; init; }

    public DateTime? EditedUtc { get; init; }

    public DateTime? ResolvedUtc { get; init; }

    public Guid? ResolvedBy { get; init; }

    public DateTime? DeletedUtc { get; init; }

    public Guid? DeletedBy { get; init; }
}

/// <summary>EXP-08 version 2 (ADR 0059): a page entry, <c>pages/NNNNN.json</c>.</summary>
public sealed class PageRecord
{
    public required Guid Id { get; init; }

    public required Guid Folder { get; init; }

    public required Guid Owner { get; init; }

    public required string Title { get; init; }

    /// <summary>L10N-03: the page's language as a culture name; absent in archives written before v1.0, read as "en".</summary>
    public string? Language { get; init; }

    public required DateTime CreatedUtc { get; init; }

    public required DateTime UpdatedUtc { get; init; }

    /// <summary>The blocks, in order.</summary>
    public IReadOnlyList<PageBlockRecord> Blocks { get; init; } = [];
}

/// <summary>A block of a page; only the fields of its kind are set.</summary>
public sealed class PageBlockRecord
{
    public required Guid Id { get; init; }

    public required PageBlockKind Kind { get; init; }

    /// <summary>A text or callout block's sanitised rich text.</summary>
    public string Html { get; init; } = string.Empty;

    /// <summary>A heading's text, or the caption of a video or file, or the alternative text of an image.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>A heading's level, 2 or 3.</summary>
    public int? Level { get; init; }

    /// <summary>A guide block's guide, by its ID in the file.</summary>
    public Guid? Guide { get; init; }

    /// <summary>PAG-01 (ADR 0074): a callout's style; absent in files from before callouts on pages.</summary>
    public Nabu.Core.Guides.CalloutStyle? CalloutStyle { get; init; }

    public VideoProvider? VideoProvider { get; init; }

    /// <summary>A YouTube or Vimeo video's ID.</summary>
    public string? VideoId { get; init; }

    /// <summary>The path in <c>files/</c> of an image, an uploaded video or a file.</summary>
    public string? File { get; init; }

    /// <summary>The name a file is downloaded with.</summary>
    public string? FileName { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public required DateTime CreatedUtc { get; init; }

    public required DateTime UpdatedUtc { get; init; }
}
