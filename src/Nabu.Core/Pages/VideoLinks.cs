using System.Text.RegularExpressions;

namespace Nabu.Core.Pages;

/// <summary>
/// PAG-02 (ADR 0059): a YouTube or Vimeo address as the provider and the video's ID. Only these forms are accepted,
/// and only the ID is kept: the page embeds the provider's own player for it, never an address someone typed. An
/// unlisted Vimeo video plays only with the hash its address carries (<c>vimeo.com/{id}/{hash}</c>, or
/// <c>player.vimeo.com/video/{id}?h={hash}</c>), so its ID is kept as <c>{id}/{hash}</c>; the hash must be hexadecimal.
/// </summary>
public static partial class VideoLinks
{
    /// <summary>The longest hash of an unlisted Vimeo video kept: with its ID, it fits <see cref="PageBlock.VideoIdMaxLength"/>.</summary>
    public const int VimeoHashMaxLength = 19;

    public static bool TryParse(string? address, out VideoProvider provider, out string videoId)
    {
        provider = VideoProvider.Upload;
        videoId = string.Empty;
        if (string.IsNullOrWhiteSpace(address) || address.Length > 2048
            || !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.TrimEnd('/');
        string? id = null;
        if (host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "youtube-nocookie.com" or "www.youtube-nocookie.com")
        {
            id = path == "/watch" ? QueryValue(uri.Query, "v")
                : path.StartsWith("/embed/", StringComparison.Ordinal) ? path["/embed/".Length..]
                : path.StartsWith("/shorts/", StringComparison.Ordinal) ? path["/shorts/".Length..]
                : null;
            provider = VideoProvider.YouTube;
        }
        else if (host == "youtu.be")
        {
            id = path.TrimStart('/');
            provider = VideoProvider.YouTube;
        }
        else if (host is "vimeo.com" or "www.vimeo.com")
        {
            // vimeo.com/{id}, or vimeo.com/{id}/{hash} for an unlisted video.
            var parts = path.TrimStart('/').Split('/');
            id = parts.Length switch
            {
                1 => VimeoVideo(parts[0], null),
                2 => VimeoVideo(parts[0], parts[1]),
                _ => null,
            };
            provider = VideoProvider.Vimeo;
        }
        else if (host == "player.vimeo.com" && path.StartsWith("/video/", StringComparison.Ordinal))
        {
            // player.vimeo.com/video/{id}, with ?h={hash} for an unlisted video.
            id = VimeoVideo(path["/video/".Length..], QueryValue(uri.Query, "h"));
            provider = VideoProvider.Vimeo;
        }

        if (id is null || !(provider == VideoProvider.YouTube ? YouTubeId() : VimeoId()).IsMatch(id))
        {
            provider = VideoProvider.Upload;
            return false;
        }

        videoId = id;
        return true;
    }

    /// <summary>
    /// The player address a page embeds (YouTube without cookies, Vimeo without tracking); an unlisted Vimeo video's
    /// hash goes to its player as <c>h</c>.
    /// </summary>
    public static string PlayerUrl(VideoProvider provider, string videoId) => provider switch
    {
        VideoProvider.YouTube => $"https://www.youtube-nocookie.com/embed/{Uri.EscapeDataString(videoId)}",
        VideoProvider.Vimeo => SplitVimeo(videoId) is (var id, { } hash)
            ? $"https://player.vimeo.com/video/{Uri.EscapeDataString(id)}?h={Uri.EscapeDataString(hash)}&dnt=1"
            : $"https://player.vimeo.com/video/{Uri.EscapeDataString(videoId)}?dnt=1",
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    /// <summary>The address of the video on the provider's site, for people who prefer to watch it there.</summary>
    public static string WatchUrl(VideoProvider provider, string videoId) => provider switch
    {
        VideoProvider.YouTube => $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}",
        VideoProvider.Vimeo => SplitVimeo(videoId) is (var id, { } hash)
            ? $"https://vimeo.com/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(hash)}"
            : $"https://vimeo.com/{Uri.EscapeDataString(videoId)}",
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    /// <summary>A kept Vimeo ID as the video's number and, for an unlisted video, its hash.</summary>
    private static (string Id, string? Hash) SplitVimeo(string videoId)
    {
        var slash = videoId.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? (videoId, null) : (videoId[..slash], videoId[(slash + 1)..]);
    }

    /// <summary>The ID kept for a Vimeo video: its number, and its hash when it has one; null when either is not valid.</summary>
    private static string? VimeoVideo(string number, string? hash)
    {
        if (!VimeoNumber().IsMatch(number))
        {
            return null;
        }

        if (string.IsNullOrEmpty(hash))
        {
            return number;
        }

        return VimeoHash().IsMatch(hash) ? number + "/" + hash : null;
    }

    private static string? QueryValue(string query, string name)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && pair[0] == name)
            {
                return Uri.UnescapeDataString(pair[1]);
            }
        }

        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex YouTubeId();

    /// <summary>A Vimeo ID as kept: the video's number, then perhaps a slash and an unlisted video's hash.</summary>
    [GeneratedRegex("^[0-9]{1,12}(/[0-9a-fA-F]{6,19})?$")]
    private static partial Regex VimeoId();

    [GeneratedRegex("^[0-9]{1,12}$")]
    private static partial Regex VimeoNumber();

    [GeneratedRegex("^[0-9a-fA-F]{6,19}$")]
    private static partial Regex VimeoHash();
}
