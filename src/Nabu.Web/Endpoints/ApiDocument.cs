using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Localization;
using Microsoft.OpenApi;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Endpoints;

/// <summary>
/// EXT-02 (ADR 0064): an endpoint kept for clients that still call it, with its replacement. Its answers carry
/// <c>Deprecation</c> (RFC 9745, the day it was deprecated) and a <c>Link</c> to the replacement, and the OpenAPI
/// document marks it deprecated. It stays in this version of the API: only a new major version removes it. Once that
/// version's end is set (<see cref="Sunset"/>), its answers carry <c>Sunset</c> (RFC 8594) as well.
/// </summary>
public sealed record ApiDeprecation(DateOnly Since, string Successor, DateOnly? Sunset = null);

/// <summary>EXT-02 (ADR 0064): the versions of the API, and when they end.</summary>
public static class ApiVersions
{
    /// <summary>
    /// The day from which version 1 may stop answering, sent as <c>Sunset</c> by every deprecated call of version 1.
    /// None yet: version 1 has no end until <c>/api/v2</c> comes, and then runs beside it for at least twelve months
    /// from the release that brings it (ADR 0064, <c>docs/api-versioning.md</c>). That release sets this date.
    /// </summary>
    public static DateOnly? Version1Sunset => null;
}

/// <summary>EXT-01 and EXT-02 (ADR 0064): the OpenAPI document's description, its bearer tokens, and deprecations.</summary>
internal static partial class ApiDocument
{
    public const string BearerScheme = "Bearer";

    /// <summary>
    /// Marks the endpoint deprecated since <paramref name="since"/> in favour of <paramref name="successor"/>, a route
    /// template whose parameters (<c>{guideId}</c>) are filled in from the request's own in each answer's <c>Link</c>.
    /// <paramref name="sunset"/>, the day from which it may stop answering, is version 1's end unless given: within
    /// version 1 nothing ends sooner (ADR 0064).
    /// </summary>
    public static TBuilder Deprecated<TBuilder>(this TBuilder builder, DateOnly since, string successor, DateOnly? sunset = null)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        var deprecation = new ApiDeprecation(since, successor, sunset ?? ApiVersions.Version1Sunset);
        builder.WithMetadata(deprecation);
        builder.AddEndpointFilter(async (context, next) =>
        {
            AddHeaders(context.HttpContext, deprecation);
            return await next(context);
        });
        return builder;
    }

    /// <summary>The versioning policy, for the <c>sunset</c> link (RFC 8594, section 6): the reference page, which shows it.</summary>
    public const string VersioningPolicy = "/developers/api";

    /// <summary>
    /// EXT-02: <c>Deprecation: @&lt;Unix time&gt;</c> (RFC 9745) and <c>Link: &lt;replacement&gt;;
    /// rel="successor-version"</c> (RFC 8288); once an end is set, <c>Sunset: &lt;HTTP date&gt;</c> (RFC 8594) and a
    /// <c>Link</c> to the versioning policy with <c>rel="sunset"</c>.
    /// </summary>
    internal static void AddHeaders(HttpContext http, ApiDeprecation deprecation)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(deprecation);
        var link = RouteParameter().Replace(deprecation.Successor, m =>
            http.Request.RouteValues.TryGetValue(m.Groups[1].Value, out var value) && value is not null
                ? Uri.EscapeDataString(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty)
                : m.Value);
        http.Response.Headers["Deprecation"] = "@" + Midnight(deprecation.Since).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        http.Response.Headers.Append("Link", $"<{link}>; rel=\"successor-version\"");
        if (deprecation.Sunset is { } sunset)
        {
            http.Response.Headers["Sunset"] = Midnight(sunset).ToString("r", CultureInfo.InvariantCulture);
            http.Response.Headers.Append("Link", $"<{VersioningPolicy}>; rel=\"sunset\"; type=\"text/html\"");
        }
    }

    private static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public static void Configure(OpenApiOptions options)
    {
        options.AddDocumentTransformer((document, context, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "Nabu API",
                Version = "v1",
                Description = """
                    Nabu's REST API, version 1 (`/api/v1`). Calls need a personal access token or a workspace API key,
                    sent as a bearer token; a token that reaches more than one workspace names the workspace in the
                    `X-Nabu-Workspace` header (its slug or ID). Errors are Problem Details (RFC 9457).

                    **Versioning.** Version 1 only grows: new calls, new optional fields in requests, new fields and new
                    enum values in answers. A client should ignore fields it does not know and allow for enum values it
                    has not seen. Anything else (a field removed or renamed, a type or meaning changed, a call removed)
                    waits for a new major version, `/api/v2`, which runs beside version 1 for at least twelve months.
                    A call that has a replacement is marked deprecated here and answers with a `Deprecation` header
                    and a `Link` to its replacement; it keeps working in version 1. Once version 1's end is set, they
                    also answer with a `Sunset` header, the day from which they may stop working.
                    """,
            };
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes[BearerScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                Description = BearerDescription(context.ApplicationServices.GetRequiredService<IStringLocalizer<SharedResource>>()),
            };
            document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(BearerScheme, document)] = [] }];
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            var metadata = context.Description.ActionDescriptor.EndpointMetadata;
            if (metadata.OfType<IAllowAnonymous>().Any())
            {
                operation.Security = []; // anyone may call it, without a token
            }
            else if (metadata.OfType<ApiScopeMetadata>().LastOrDefault() is { Scope: { } scope })
            {
                // SEC-08 (ADR 0084): the scope a token needs, as a role name of the bearer requirement (OpenAPI 3.1).
                operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(BearerScheme, context.Document)] = [scope] }];
            }

            if (metadata.OfType<ApiDeprecation>().FirstOrDefault() is { } deprecation)
            {
                operation.Deprecated = true;
                var ends = deprecation.Sunset is { } sunset
                    ? string.Create(CultureInfo.InvariantCulture, $" It may stop working from {sunset:yyyy-MM-dd}.")
                    : string.Empty;
                operation.Description = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Deprecated since {deprecation.Since:yyyy-MM-dd}: use {deprecation.Successor}.{ends} {operation.Description}").Trim();
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>SEC-08 (ADR 0084): the bearer scheme, with every scope a token can have and what it allows.</summary>
    private static string BearerDescription(IStringLocalizer l) =>
        "A personal access token or a workspace API key. Each call names the scope a token needs to call it; "
        + "a token reaches only calls whose scope it has. The scopes:\n\n"
        + string.Join('\n', ApiScopes.All.Select(s => $"- `{s.Name}`: {s.Describe(l)}"));

    [GeneratedRegex(@"\{(\w+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex RouteParameter();
}
