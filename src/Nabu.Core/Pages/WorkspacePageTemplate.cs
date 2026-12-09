namespace Nabu.Core.Pages;

/// <summary>
/// PAG-05 (ADR 0074): a page an admin saved as a template of the workspace. Members see it next to the built-in
/// templates when they make a page; a new page starts with a copy of its blocks. The blocks are kept as they were when
/// it was saved (<see cref="Content"/>, JSON), so later changes to the page do not change the template.
/// </summary>
public sealed class WorkspacePageTemplate
{
    public const int NameMaxLength = 100;
    public const int DescriptionMaxLength = 300;

    /// <summary>A workspace keeps at most this many templates of its own.</summary>
    public const int MaxPerWorkspace = 50;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid WorkspaceId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>The page's title and blocks, as JSON (a page snapshot).</summary>
    public string Content { get; set; } = string.Empty;

    public Guid CreatedById { get; set; }

    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// PAG-05 (ADR 0074): a stored file (image, video or download) a template's blocks use, so the storage clean-up keeps
/// it while the template exists. Templates share the page's stored files rather than copying them (ADR 0027).
/// </summary>
public sealed class WorkspacePageTemplateFile
{
    public Guid TemplateId { get; set; }

    public string FileKey { get; set; } = string.Empty;
}
