using System.Globalization;
using System.Net.Mime;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Web.Accounts;

namespace Nabu.Web.HoneyTraps;

/// <summary>
/// SEC-20 (ADR 0091): refuses everything a blocked address or account asks for, with 403 and a page that says so, because
/// some of those blocked are there by mistake and need to know whom to ask. The address is checked first of all, before
/// any file or page; the account as soon as it is known, however it signed in. Both cost a look-up in memory.
/// </summary>
internal static class BlockedVisitors
{
    /// <summary>Refuses blocked addresses. Goes after the forwarded headers, which say whose address it is (DEP-18).</summary>
    public static IApplicationBuilder UseBlockedAddresses(this IApplicationBuilder app)
    {
        var blocks = app.ApplicationServices.GetRequiredService<BlockList>();
        return app.MapWhen(context => blocks.IsBlocked(context.Connection.RemoteIpAddress), blocked => Refuse(blocked, new HoneyTrapOutcome(UserBlocked: false, AddressBlocked: true)));
    }

    /// <summary>Refuses blocked accounts, API keys' included. Goes after authentication.</summary>
    public static IApplicationBuilder UseBlockedUsers(this IApplicationBuilder app)
    {
        var blocks = app.ApplicationServices.GetRequiredService<BlockList>();
        return app.MapWhen(context => blocks.IsBlocked(context.User.FindUserId()), blocked => Refuse(blocked, new HoneyTrapOutcome(UserBlocked: true, AddressBlocked: false)));
    }

    /// <summary>The refusal: a page without styles or scripts, which would be refused too, or Problem Details for the API.</summary>
    public static async Task WriteAsync(HttpContext context, HoneyTrapOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(outcome);
        var l = context.RequestServices.GetRequiredService<IStringLocalizer<SharedResource>>();
        string title = outcome.UserBlocked ? l["Your account is blocked"] : l["Your IP address is blocked"];
        string why = outcome.UserBlocked
            ? l["Something done with your account looked like part of an attack. If it wasn't you, someone else may be using your account."]
            : l["A request from your IP address looked like part of an attack, so Nabu refuses all of them."];
        string what = !outcome.UserBlocked && context.Connection.RemoteIpAddress is { } address
            ? l["If this is a mistake, contact the people who run this Nabu server and give them this address: {0}", VisitorNetwork.Of(address)]
            : l["If this is a mistake, contact the people who run this Nabu server. They can let you back in."];
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            await TypedResults.Problem(title: title, detail: why + " " + what, statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
            return;
        }

        var html = HtmlEncoder.Default;
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = MediaTypeNames.Text.Html + "; charset=utf-8";
        await context.Response.WriteAsync(
            $"<!DOCTYPE html><html lang=\"{html.Encode(CultureInfo.CurrentUICulture.Name)}\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
            + $"<title>{html.Encode(title)} · Nabu</title></head><body><main><h1>{html.Encode(title)}</h1><p>{html.Encode(why)}</p><p>{html.Encode(what)}</p></main></body></html>",
            context.RequestAborted);
    }

    private static void Refuse(IApplicationBuilder app, HoneyTrapOutcome outcome)
    {
        // In the reader's language, which the rest of the pipeline would only work out later.
        app.UseRequestLocalization();
        app.Run(context => WriteAsync(context, outcome));
    }
}

/// <summary>SEC-20: <see cref="BlockedVisitors.WriteAsync"/> as the result of a page.</summary>
internal sealed class BlockedVisitorResult(HoneyTrapOutcome outcome) : IActionResult
{
    public Task ExecuteResultAsync(ActionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return BlockedVisitors.WriteAsync(context.HttpContext, outcome);
    }
}
