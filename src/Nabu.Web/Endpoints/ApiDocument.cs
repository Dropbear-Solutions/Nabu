using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Nabu.Web.Endpoints;

/// <summary>
/// EXT-02 (ADR 0064): an endpoint kept for clients that still call it, with its replacement. Its answers carry
/// <c>Deprecation</c> (RFC 9745, the day it was deprecated) and a <c>Link</c> to the replacement, and the OpenAPI
/// document marks it deprecated. It stays in this version of the API: only a new major version removes it.
/// </summary>
public sealed record ApiDeprecation(DateOnly Since, string Successor);

/// <summary>EXT-01 and EXT-02 (ADR 0064): the OpenAPI document's description, its bearer tokens, and deprecations.</summary>
internal static partial class ApiDocument
{
    public const string BearerScheme = "Bearer";

    /// <summary>
    /// Marks the endpoint deprecated since <paramref name="since"/> in favour of <paramref name="successor"/>, a route
    /// template whose parameters (<c>{guideId}</c>) are filled in from the request's own in each answer's <c>Link</c>.
    /// </summary>
    public static TBuilder Deprecated<TBuilder>(this TBuilder builder, DateOnly since, string successor)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        var deprecation = new ApiDeprecation(since, successor);
        var at = "@" + new DateTimeOffset(since.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        builder.WithMetadata(deprecation);
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var link = RouteParameter().Replace(successor, m =>
                http.Request.RouteValues.TryGetValue(m.Groups[1].Value, out var value) && value is not null
                    ? Uri.EscapeDataString(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty)
                    : m.Value);
            http.Response.Headers["Deprecation"] = at;
            http.Response.Headers.Append("Link", $"<{link}>; rel=\"successor-version\"");
            return await next(context);
        });
        return builder;
    }

    public static void Configure(OpenApiOptions options)
    {
        options.AddDocumentTransformer((document, _, _) =>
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
                    and a `Link` to its replacement; it keeps working in version 1.
                    """,
            };
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes[BearerScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                Description = "A personal access token or a workspace API key.",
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

            if (metadata.OfType<ApiDeprecation>().FirstOrDefault() is { } deprecation)
            {
                operation.Deprecated = true;
                operation.Description = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Deprecated since {deprecation.Since:yyyy-MM-dd}: use {deprecation.Successor}. {operation.Description}").Trim();
            }

            return Task.CompletedTask;
        });
    }

    [GeneratedRegex(@"\{(\w+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex RouteParameter();
}
