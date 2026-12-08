using Microsoft.AspNetCore.Mvc.Filters;
using Nabu.Core.Features;

namespace Nabu.Web.Configuration;

/// <summary>ADR 0020: an unfinished feature answers 404, exactly like a route that does not exist.</summary>
public static class FeatureGates
{
    /// <summary>Answers 404 for this endpoint (or group) while <paramref name="feature"/> is switched off.</summary>
    public static TBuilder RequireFeature<TBuilder>(this TBuilder builder, Feature feature)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<IFeatureFlags>().IsEnabled(feature)
                ? await next(context)
                : Results.NotFound());
}

/// <summary>ADR 0020: a Razor page that answers 404 while <see cref="Feature"/> is switched off.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class RequireFeatureAttribute(Feature feature) : Attribute, IAsyncPageFilter
{
    public Feature Feature { get; } = feature;

    public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

    public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (!context.HttpContext.RequestServices.GetRequiredService<IFeatureFlags>().IsEnabled(Feature))
        {
            context.Result = new Microsoft.AspNetCore.Mvc.NotFoundResult();
            return;
        }

        await next();
    }
}
