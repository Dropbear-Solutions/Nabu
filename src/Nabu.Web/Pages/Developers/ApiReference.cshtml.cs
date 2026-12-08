using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Nabu.Web.Pages.Developers;

/// <summary>
/// EXT-01 (ADR 0064): the API reference, drawn in the browser by Swagger UI from the server's own OpenAPI document,
/// for anyone (the document is public, as the code is). Swagger UI is served from this server and fetches nothing
/// from anywhere else; trying a call needs a token of the reader's own.
/// </summary>
[AllowAnonymous]
public sealed class ApiReferenceModel : PageModel
{
    public void OnGet()
    {
    }
}
