using System.Net.Mime;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.HoneyTraps;

namespace Nabu.Web.HoneyTraps;

/// <summary>SEC-20 (ADR 0091): sets the honey traps in the web app. Whether any is on is up to <c>HoneyTraps</c> in the settings.</summary>
internal static class HoneyTrapSetup
{
    public static IServiceCollection AddNabuHoneyTraps(this IServiceCollection services)
    {
        services.AddSingleton<HoneyTrapVisits>();
        services.AddSingleton<HiddenLinks>();
        services.AddScoped<DecoyAccounts>();
        return services;
    }

    /// <summary>
    /// <c>/robots.txt</c>, while there is a trap for it: well-behaved crawlers stay out of the bait's folder, which leaves
    /// those that ignore it, and people who read it to see what is worth hiding.
    /// </summary>
    public static IEndpointRouteBuilder MapHoneyTrapEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/robots.txt", IResult (HoneyTrapRules rules) =>
                rules.IsSet(HoneyTrapKind.HiddenLink) || rules.IsSet(HoneyTrapKind.DecoyAddress)
                    ? TypedResults.Text($"User-agent: *\nDisallow: {DecoyAddresses.BaitFolder}/\n", MediaTypeNames.Text.Plain)
                    : TypedResults.NotFound())
            .AllowAnonymous()
            .ExcludeFromDescription();
        return app;
    }
}
