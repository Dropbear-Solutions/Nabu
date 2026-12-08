using Nabu.Core.Workspaces;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// BRD-01 (ADR 0066): <c>/brand/{rrggbb}.css</c>, the custom properties of a colour (<see cref="BrandStyles"/>). Open to
/// anyone, as a colour is no secret and shared guides use it; the same colour always gives the same sheet, so it is
/// cached for a year.
/// </summary>
internal static class BrandEndpoints
{
    public static IEndpointRouteBuilder MapBrandEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(BrandStyles.Prefix + "{file}", (string file, HttpContext context) =>
            {
                if (!file.EndsWith(".css", StringComparison.Ordinal)
                    || file.Length != 10
                    || Branding.NormaliseColour(file[..6], out var valid) is not { } colour
                    || !valid
                    || colour[1..] != file[..6])
                {
                    return Results.NotFound();
                }

                context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                return Results.Text(BrandStyles.Css(colour), "text/css; charset=utf-8");
            })
            .AllowAnonymous()
            .ExcludeFromDescription();
        return app;
    }
}
