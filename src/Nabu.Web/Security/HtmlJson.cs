using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Nabu.Web.Security;

/// <summary>
/// SEC-14: JSON to embed in an HTML page. The API's JSON options use ASP.NET Core's relaxed encoder, which leaves
/// <c>&lt;</c>, <c>&gt;</c> and <c>&amp;</c> as they are; inside a script element that would let text such as a guide's
/// title close the element and inject markup. This uses the same options with the default encoder, which escapes them.
/// </summary>
public static class HtmlJson
{
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> SafeOptions = [];

    public static string Serialize<T>(T value, JsonSerializerOptions apiOptions)
    {
        ArgumentNullException.ThrowIfNull(apiOptions);
        var options = SafeOptions.GetValue(apiOptions, static api => new JsonSerializerOptions(api) { Encoder = JavaScriptEncoder.Default });
        return JsonSerializer.Serialize(value, options);
    }
}
