using System.Diagnostics.CodeAnalysis;

namespace Nabu.Infrastructure.Media;

public enum MediaContextKind
{
    /// <summary>An image of a guide (a step's original or one of its renditions).</summary>
    Guide,
}

/// <summary>
/// ADR 0027: the item a signed media URL serves a blob for. A content-addressed blob can belong to many guides, so the
/// key alone no longer says whose it is; the URL names the item, the signature covers it, and the media endpoint
/// checks on every request that the item still shows the blob and that the audience may still see the item.
/// </summary>
public readonly record struct MediaContext(MediaContextKind Kind, Guid Id)
{
    public static MediaContext ForGuide(Guid guideId) => new(MediaContextKind.Guide, guideId);

    /// <summary>The query-string form: <c>g</c> followed by the 32-digit ID.</summary>
    public override string ToString() => "g" + Id.ToString("N");

    public static bool TryParse([NotNullWhen(true)] string? value, out MediaContext context)
    {
        context = default;
        if (value is not { Length: 33 } || value[0] != 'g' || !Guid.TryParseExact(value.AsSpan(1), "N", out var id))
        {
            return false;
        }

        context = ForGuide(id);
        return true;
    }
}
