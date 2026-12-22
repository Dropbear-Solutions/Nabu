using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Ai;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Library;
using Nabu.Web.Endpoints;
using Nabu.Web.Guides;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Guides;

/// <summary>
/// EDT-01 to EDT-05, IMG-01 to IMG-03, PRV-02: the guide editor. Only people who can edit the guide reach it (404 for
/// a guide they cannot see, 403 for one they can only read). The page carries the guide as JSON in the same shape as
/// <c>GET /api/v1/guides/{id}</c>, except that images point to the stable address of the editor image (blurs and
/// redactions baked in, PRV-07), which keeps working
/// however long the editor stays open; <c>wwwroot/js/pages/editor.js</c> builds the editor and autosaves through the
/// step API.
/// </summary>
[Authorize(Policy = Policies.GuideEdit)]
[HoneyTraps.OpensItem] // SEC-20
public sealed class EditorModel(NabuDbContext db, IOptions<JsonOptions> jsonOptions, TagService tags, ApprovalPolicy approvals, StepSources sources, AiSettingsService ai) : PageModel
{
    public GuideAccess Access { get; private set; } = null!;

    /// <summary>AI-02 to AI-05 (ADR 0062): whether AI can be used for the guide's workspace now, and if not, why.</summary>
    public AiStatus? Ai { get; private set; }

    /// <summary>The AI panel is shown while AI is on for the server and the workspace (also once the month's allowance is used, to say so).</summary>
    public bool ShowAi => Ai?.Visible == true;

    /// <summary>COL-04 (ADR 0058): the approvals the guide's folders require before readers get a change; 0 for none.</summary>
    public int RequiredApprovals { get; private set; }

    /// <summary>LIB-04: the guide's tags as JSON for <c>guide-tags.js</c>, safe inside an attribute.</summary>
    public string TagsJson { get; private set; } = "[]";

    /// <summary>LIB-04: Editors and above make new tags by typing a new name.</summary>
    public bool CanCreateTags => WorkspacePermissions.CanRecord(Access.Role);

    /// <summary>The guide for the editor script, as JSON that is safe inside a script element.</summary>
    public string DataJson { get; private set; } = "{}";

    public string ViewerUrl => $"/guides/{Access.Guide.Id}";

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Access = HttpContext.GetGuideAccess();
        var guide = Access.Guide;
        RequiredApprovals = await approvals.RequiredForFolderAsync(guide.FolderId, cancellationToken);
        Ai = await ai.StatusAsync(guide.WorkspaceId, cancellationToken);
        var guideTags = (await tags.ForGuidesAsync([guide.Id], cancellationToken)).GetValueOrDefault(guide.Id) ?? [];
        TagsJson = System.Text.Json.JsonSerializer.Serialize(guideTags.Select(t => new { id = t.Id, name = t.Name, colour = t.Colour ?? "grey" }));
        var steps = await db.Steps.AsNoTracking()
            .Where(s => s.GuideId == guide.Id)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedUtc).ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);

        // IMG-07 (ADR 0066): the workspace's colour joins the annotation colours.
        var brandColour = await db.Workspaces.AsNoTracking().Where(w => w.Id == guide.WorkspaceId).Select(w => w.BrandColour).SingleOrDefaultAsync(cancellationToken);
        var numbers = StepNumbers.Of(steps.Select(s => s.Kind));

        // EDT-11 (ADR 0077): the titles of the guides rows were copied from, only of those the person can read.
        var sourceTitles = await sources.TitlesAsync(Access, steps.Where(s => s.SourceGuideId is not null).Select(s => s.SourceGuideId!.Value), cancellationToken);
        var data = new EditorData(
            guide.Id,
            guide.Title,
            guide.DescriptionHtml,
            guide.Status,
            Convert.ToBase64String(guide.RowVersion),
            [.. steps.Select((s, i) => GuideEndpoints.ToStepResponse(s, numbers[i], GuideImageEndpoints.EditableImage(guide.Id, s), canEdit: true))],
            Guide.MaxSteps,
            StepView.MaxBlurs,
            AnnotationStyleData.For(brandColour),
            RequiredApprovals,
            sourceTitles);

        // Escapes <, > and &, so no text in the guide can close the script element the JSON sits in (SEC-14).
        DataJson = HtmlJson.Serialize(data, jsonOptions.Value.SerializerOptions);

        // The editor changes the guide on every keystroke: never serve it from the back/forward cache or a proxy.
        Response.Headers.CacheControl = "no-store";
    }

    private sealed record EditorData(
        Guid Id,
        string Title,
        string DescriptionHtml,
        GuideStatus Status,
        string RowVersion,
        IReadOnlyList<StepResponse> Steps,
        int MaxSteps,
        int MaxBlurs,
        AnnotationStyleData AnnotationStyle,
        int RequiredApprovals,
        IReadOnlyDictionary<Guid, string> SourceTitles);
}

/// <summary>
/// ADR 0055: the numbers annotations are drawn with (<see cref="Nabu.Core.Guides.AnnotationStyle"/>), sent to the
/// editor so that it draws them as the server's renderer does.
/// </summary>
public sealed record AnnotationStyleData(
    IReadOnlyList<string> Palette,
    IReadOnlyList<string> HighContrastPalette,
    string DefaultColor,
    double UnitMinimum,
    double UnitDivisor,
    IReadOnlyDictionary<string, double> StrokeScale,
    IReadOnlyDictionary<string, double> FontScale,
    IReadOnlyDictionary<string, double> BadgeScale,
    double ArrowHeadLength,
    double ArrowHeadHalfWidth,
    double LabelPadding,
    double LabelRadius,
    double LineHeight,
    double SpotlightDim,
    double HaloWidth,
    string FontFamily,
    int MaxAnnotations,
    int MaxPoints,
    int MaxTextLength,
    int MaxNumber,
    int MaxViewLength)
{
    /// <summary>IMG-07 (ADR 0066): the workspace's colour, first in the palette, named for the editor; none without one.</summary>
    public string? BrandColor { get; init; }

    /// <summary>The style with the workspace's colour, <c>#rrggbb</c>, first in the palette (unless it is in it already).</summary>
    public static AnnotationStyleData For(string? brandColour)
    {
        if (brandColour is null)
        {
            return Current;
        }

        var colour = brandColour.ToUpperInvariant();
        return Current with
        {
            BrandColor = colour,
            Palette = Current.Palette.Contains(colour, StringComparer.Ordinal) ? Current.Palette : [colour, .. Current.Palette],
        };
    }

    public static AnnotationStyleData Current { get; } = new(
        Nabu.Core.Guides.AnnotationStyle.Palette,
        Nabu.Core.Guides.AnnotationStyle.HighContrastPalette,
        Nabu.Core.Guides.AnnotationStyle.DefaultColor,
        Nabu.Core.Guides.AnnotationStyle.UnitMinimum,
        Nabu.Core.Guides.AnnotationStyle.UnitDivisor,
        Nabu.Core.Guides.AnnotationStyle.StrokeScale.ToDictionary(p => p.Key.ToString(), p => p.Value),
        Nabu.Core.Guides.AnnotationStyle.FontScale.ToDictionary(p => p.Key.ToString(), p => p.Value),
        Nabu.Core.Guides.AnnotationStyle.BadgeScale.ToDictionary(p => p.Key.ToString(), p => p.Value),
        Nabu.Core.Guides.AnnotationStyle.ArrowHeadLength,
        Nabu.Core.Guides.AnnotationStyle.ArrowHeadHalfWidth,
        Nabu.Core.Guides.AnnotationStyle.LabelPadding,
        Nabu.Core.Guides.AnnotationStyle.LabelRadius,
        Nabu.Core.Guides.AnnotationStyle.LineHeight,
        Nabu.Core.Guides.AnnotationStyle.SpotlightDim,
        Nabu.Core.Guides.AnnotationStyle.HaloWidth,
        Nabu.Core.Guides.AnnotationStyle.FontFamily,
        StepView.MaxAnnotations,
        Annotation.MaxPoints,
        Annotation.MaxTextLength,
        Annotation.MaxNumber,
        Step.ViewJsonMaxLength);
}
