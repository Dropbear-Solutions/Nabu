using System.Diagnostics.CodeAnalysis;

namespace Nabu.Infrastructure.Media;

public enum MediaContextKind
{
    /// <summary>An image of a guide (a step's original or one of its renditions).</summary>
    Guide,

    /// <summary>PAG-02 (ADR 0080): the file of a page's image, video or file block, or a rendition of its image.</summary>
    Page,
}

/// <summary>
/// ADR 0027: the item a signed media URL serves a blob for. A content-addressed blob can belong to many guides, so the
/// key alone no longer says whose it is; the URL names the item, the signature covers it, and the media endpoint
/// checks on every request that the item still shows the blob and that the audience may still see the item.
/// </summary>
public readonly record struct MediaContext(MediaContextKind Kind, Guid Id)
{
    public static MediaContext ForGuide(Guid guideId) => new(MediaContextKind.Guide, guideId);

    /// <summary>PAG-02 (ADR 0080): a file shown on a page.</summary>
    public static MediaContext ForPage(Guid pageId) => new(MediaContextKind.Page, pageId);

    /// <summary>The query-string form: <c>g</c> (a guide) or <c>p</c> (a page) followed by the 32-digit ID.</summary>
    public override string ToString() => (Kind == MediaContextKind.Page ? "p" : "g") + Id.ToString("N");

    public static bool TryParse([NotNullWhen(true)] string? value, out MediaContext context)
    {
        context = default;
        if (value is not { Length: 33 } || !Guid.TryParseExact(value.AsSpan(1), "N", out var id))
        {
            return false;
        }

        switch (value[0])
        {
            case 'g':
                context = ForGuide(id);
                return true;
            case 'p':
                context = ForPage(id);
                return true;
            default:
                return false;
        }
    }
}
