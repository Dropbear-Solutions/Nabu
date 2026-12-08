namespace Nabu.Web.Security;

/// <summary>
/// SEC-14: sources allowed by the Content Security Policy. Scripts and styles are same-origin only (no inline script;
/// a per-request nonce is available for the rare case that needs one). Modules that redirect a form post to another
/// origin, such as Microsoft sign-in, add that origin to <see cref="FormAction"/>.
/// </summary>
public sealed class ContentSecurityPolicyOptions
{
    public List<string> FormAction { get; } = ["'self'"];

    public List<string> ConnectSource { get; } = ["'self'"];

    public List<string> ImageSource { get; } = ["'self'", "data:", "blob:"];
}
