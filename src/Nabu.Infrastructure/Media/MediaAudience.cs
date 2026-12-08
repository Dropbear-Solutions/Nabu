using System.Diagnostics.CodeAnalysis;

namespace Nabu.Infrastructure.Media;

public enum MediaAudienceKind
{
    /// <summary>A signed-in person; the request must come from that person.</summary>
    User,

    /// <summary>The viewers of a share link; the link must still be active (SHR-02).</summary>
    Link,
}

/// <summary>
/// Whom a signed media URL was issued to. It is part of the signature, and the media endpoint checks the audience's
/// access to the guide again on every request, so a URL that leaks, or outlives a revoked share, still answers 404.
/// </summary>
public readonly record struct MediaAudience(MediaAudienceKind Kind, Guid Id)
{
    public static MediaAudience ForUser(Guid userId) => new(MediaAudienceKind.User, userId);

    public static MediaAudience ForLink(Guid linkId) => new(MediaAudienceKind.Link, linkId);

    /// <summary>The query-string form: <c>u</c> or <c>l</c> followed by the 32-digit ID.</summary>
    public override string ToString() => (Kind == MediaAudienceKind.User ? "u" : "l") + Id.ToString("N");

    public static bool TryParse([NotNullWhen(true)] string? value, out MediaAudience audience)
    {
        audience = default;
        if (value is not { Length: 33 } || !Guid.TryParseExact(value.AsSpan(1), "N", out var id))
        {
            return false;
        }

        switch (value[0])
        {
            case 'u':
                audience = ForUser(id);
                return true;
            case 'l':
                audience = ForLink(id);
                return true;
            default:
                return false;
        }
    }
}
