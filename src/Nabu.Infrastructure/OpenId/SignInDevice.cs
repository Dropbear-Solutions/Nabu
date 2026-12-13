using System.Collections.Immutable;
using System.Text.Json;

namespace Nabu.Infrastructure.OpenId;

/// <summary>
/// SEC-12 (ADR 0038): the browser and address an extension or desktop sign-in began from, kept as two properties of its
/// OpenIddict authorization, so the person's list of signed-in devices can show where each one is. Personal data: it is
/// in the person's export and goes with the authorization, which is revoked when they are signed out everywhere or erased
/// and deleted two weeks later.
/// </summary>
public static class SignInDevice
{
    /// <summary>The user agent of the browser that signed in (the extension's own browser, or the desktop recorder's).</summary>
    public const string UserAgentProperty = "nabu_user_agent";

    /// <summary>The client address the sign-in came from, after a trusted proxy's forwarded headers (DEP-18).</summary>
    public const string AddressProperty = "nabu_address";

    /// <summary>The two properties to store, leaving out the ones that are not known.</summary>
    public static IEnumerable<KeyValuePair<string, JsonElement>> Properties(string? userAgent, string? address)
    {
        if (!string.IsNullOrEmpty(userAgent))
        {
            yield return new(UserAgentProperty, JsonSerializer.SerializeToElement(userAgent));
        }

        if (!string.IsNullOrEmpty(address))
        {
            yield return new(AddressProperty, JsonSerializer.SerializeToElement(address));
        }
    }

    /// <summary>A stored property as text, or null.</summary>
    public static string? Read(ImmutableDictionary<string, JsonElement> properties, string name) =>
        properties is not null && properties.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
