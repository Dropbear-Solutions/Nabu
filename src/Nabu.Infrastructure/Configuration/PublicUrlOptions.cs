using System.ComponentModel.DataAnnotations;

namespace Nabu.Infrastructure.Configuration;

/// <summary>
/// DEP-18: the externally visible base URL. Every absolute URL the server generates (share links, emails,
/// OIDC redirect URIs) is built from this value, never from the request's Host header.
/// </summary>
public sealed class PublicUrlOptions : IValidatableObject
{
    [Required(ErrorMessage = "PublicBaseUrl is required, e.g. https://nabu.example.com.")]
    public string PublicBaseUrl { get; set; } = string.Empty;

    public Uri BaseUri => new(PublicBaseUrl.TrimEnd('/') + "/", UriKind.Absolute);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Uri.TryCreate(PublicBaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            yield return new ValidationResult(
                "PublicBaseUrl must be an absolute http(s) URL without a query string, e.g. https://nabu.example.com.",
                [nameof(PublicBaseUrl)]);
        }
        else if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            // SEC-10: TLS is required. Plain http is only for trying Nabu on this computer.
            yield return new ValidationResult(
                "PublicBaseUrl must start with https:// (SEC-10): put Nabu behind Cloudflare Tunnel or an Nginx proxy that " +
                "handles TLS. Only http://localhost is allowed without TLS, for development.",
                [nameof(PublicBaseUrl)]);
        }
    }
}
