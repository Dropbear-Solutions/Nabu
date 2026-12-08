namespace Nabu.Web.Pages;

/// <summary>SEC-08 (ADR 0037): a token or API key just made, for the partial that shows it once (<c>_NewSecret</c>).</summary>
/// <param name="Heading">Names what was made, such as "Your new token “Nightly export”".</param>
/// <param name="Secret">The token itself, which is never shown again.</param>
/// <param name="FieldLabel">The accessible name of the field that holds it.</param>
public sealed record NewSecretView(string Heading, string Secret, string FieldLabel)
{
    /// <summary>What happens to it, in place of the token's "only a fingerprint" (EXT-03: a webhook key is kept, encrypted).</summary>
    public string? Kept { get; init; }

    /// <summary>How to use it, in place of the token's "Authorization: Bearer".</summary>
    public Microsoft.AspNetCore.Html.IHtmlContent? Usage { get; init; }
}
