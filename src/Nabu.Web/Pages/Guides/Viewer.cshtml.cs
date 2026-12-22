using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Analytics;
using Nabu.Infrastructure.Analytics;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Library;
using Nabu.Web.Analytics;
using Nabu.Web.Endpoints;
using Nabu.Web.Guides;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Guides;

/// <summary>
/// SHR-03: the clean, read-only view of a guide for anyone who can see it. The guide policy answers 404 for a guide
/// the person cannot see (SEC-15). Everyone, editors included, sees the images as readers do: blur, crop and
/// highlight baked in. Everyone who can view the guide can export it (EXP-01, EXP-02, EXP-09).
/// </summary>
[Authorize(Policy = Policies.GuideView)]
[HoneyTraps.OpensItem] // SEC-20
public sealed class ViewerModel(
    NabuDbContext db,
    GuideReaders readers,
    IOptions<ExportOptions> exportOptions,
    TrashService trash,
    ViewRecorder views,
    IStringLocalizer<SharedResource> l) : PageModel
{
    public bool PdfEnabled => exportOptions.Value.PdfEnabled;

    public GuideAccess Access { get; private set; } = null!;

    /// <summary>What the person reads; null while the guide waits for its first approval (COL-04) and they cannot edit it.</summary>
    public GuideContent? Guide { get; private set; }

    /// <summary>COL-04: whether the guide's readers get a published version rather than the guide itself.</summary>
    public bool Pinned { get; private set; }

    /// <summary>SHR-07 (ADR 0060): how the guide is shown, from the address's <c>mode</c>.</summary>
    [BindProperty(SupportsGet = true, Name = GuideModes.QueryName)]
    public string? ModeValue { get; set; }

    public GuideMode Mode => GuideModes.Parse(ModeValue);

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetGuideAccess();
        var guideId = Access.Guide.Id;
        Pinned = await readers.PinnedAsync(Access.Guide, cancellationToken);
        var readable = await readers.ReadAsync(Access.Guide, Access.CanEdit, cancellationToken);
        Guide = readable is null
            ? null
            : await GuideContent.LoadAsync(db, Access.Guide, readable, (step, size) => GuideImageEndpoints.StepImagePath(guideId, step.Id, size), cancellationToken) with
            {
                PrintUrl = GuidePrintEndpoints.PrintPath(guideId),
            };
        if (Guide is not null)
        {
            // ANL-01 (ADR 0063): someone read it.
            await views.RecordAsync(ViewRequests.From(HttpContext, Access.Guide, Access.UserId, ViewSource.Viewer, Mode), cancellationToken);
        }
    }

    /// <summary>LIB-08: moves the guide to the trash (Manage needed) and returns to the library, where "Undo" restores it.</summary>
    public async Task<IActionResult> OnPostTrashAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetGuideAccess();
        var result = await trash.DeleteGuideAsync(Access, cancellationToken);
        if (!result.Succeeded)
        {
            TempData["ErrorMessage"] = result.Error;
            return RedirectToPage(new { guideId = Access.Guide.Id });
        }

        TempData["StatusMessage"] = l["“{0}” was moved to the trash.", Access.Guide.Title].Value;
        if (result.Value is { } entryId)
        {
            TempData[TrashModel.UndoKey] = entryId;
        }

        return RedirectToPage("/Index");
    }
}
