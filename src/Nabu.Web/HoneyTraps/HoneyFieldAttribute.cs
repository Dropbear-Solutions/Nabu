using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.HoneyTraps;

namespace Nabu.Web.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): marks a public form that has the field nobody can see (<c>_HoneyField</c>). A form sent with it
/// filled in comes from a bot, and nothing is done with it. It is only looked at once the form's antiforgery token has
/// been checked, so no other site can send it in a visitor's name.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class HoneyFieldAttribute : Attribute, IAsyncPageFilter
{
    /// <summary>A name bots like to fill in, and neither browsers nor password managers do.</summary>
    public const string FieldName = "Website";

    public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

    public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var http = context.HttpContext;
        if (http.RequestServices.GetRequiredService<HoneyTrapRules>().IsSet(HoneyTrapKind.HiddenField)
            && http.Request.HasFormContentType
            && !string.IsNullOrEmpty(http.Request.Form[FieldName]))
        {
            var visit = http.RequestServices.GetRequiredService<HoneyTrapVisits>().From(http, HoneyTrapKind.HiddenField, http.Request.Path);
            var outcome = await http.RequestServices.GetRequiredService<HoneyTrapService>().TriggerAsync(visit);
            context.Result = outcome.Blocked ? new BlockedVisitorResult(outcome) : new BadRequestResult();
            return;
        }

        await next();
    }
}
