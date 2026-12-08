using Microsoft.Extensions.Options;

namespace Nabu.Infrastructure.Configuration;

/// <summary>Builds absolute URLs from <see cref="PublicUrlOptions.PublicBaseUrl"/> (DEP-18).</summary>
public interface IPublicUrls
{
    Uri BaseUri { get; }

    /// <summary>Returns an absolute URL for an application-relative path such as <c>/guides/123</c>.</summary>
    Uri Absolute(string relativePath);
}

internal sealed class PublicUrls(IOptions<PublicUrlOptions> options) : IPublicUrls
{
    public Uri BaseUri { get; } = options.Value.BaseUri;

    public Uri Absolute(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (Uri.TryCreate(relativePath, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
        {
            throw new ArgumentException("Only application-relative paths are allowed.", nameof(relativePath));
        }

        return new Uri(BaseUri, relativePath.TrimStart('/'));
    }
}
