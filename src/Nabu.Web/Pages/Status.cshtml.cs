using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace Nabu.Web.Pages;

/// <summary>Friendly pages for error status codes (re-executed by the status code pages middleware).</summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public sealed class StatusModel(IStringLocalizer<SharedResource> l) : PageModel
{
    public int Code { get; private set; }

    public (string Title, string Message) Text => Code switch
    {
        // 405: a form from before the upgrade posted to an old address, which only redirects now (USR-11, ADR 0034).
        StatusCodes.Status400BadRequest or StatusCodes.Status405MethodNotAllowed => (l["The request could not be processed"], l["The form may have expired. Go back, reload the page and try again."]),
        StatusCodes.Status403Forbidden => (l["You don't have access to that"], l["Ask an owner or admin of your workspace if you need access."]),
        StatusCodes.Status404NotFound => (l["Page not found"], l["The page doesn't exist, or you don't have access to it."]),
        StatusCodes.Status429TooManyRequests => (l["Too many attempts"], l["Wait a minute, then try again."]),
        _ => (l["Something went wrong"], l["Try again in a moment."]),
    };

    public void OnGet(int code) => Code = code;

    public void OnPost(int code) => Code = code;
}
