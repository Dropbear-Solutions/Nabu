using System.Globalization;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Nabu.Core.Privacy;
using Nabu.Infrastructure.Privacy;
using Nabu.Web.Localization;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// PRV-03, PRV-05 and PRV-07 (ADR 0042, ADR 0043): how the workspace redacts sensitive data, for its Owners and Admins
/// (see the /Workspace folder policy), at <c>/w/{slug}/redaction</c>: automatic redaction and its detectors, which mask
/// step text too (PRV-06); whether the browser extension must record in strict mode (PRV-04, ADR 0047); whether this
/// server reads screenshots (PRV-10); what is kept of original screenshots and for how long redactions can be reviewed;
/// the workspace's own rules, blocked and allowed sites among them (PRV-05, CAP-16); and a tester that shows what would
/// be masked in a sample. Keeping no original needs a confirmation that says how many originals go. Each form works without scripts;
/// redaction.js shows the confirmation only when it applies and tests through the API without reloading the page.
/// </summary>
public sealed class RedactionModel(CurrentWorkspace current, RedactionSettingsService redaction, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public DetectorsInput Detectors { get; set; } = new();

    [BindProperty]
    public OriginalsInput Originals { get; set; } = new();

    [BindProperty]
    public RecordingInput Recording { get; set; } = new();

    [BindProperty]
    public RuleInput NewRule { get; set; } = new();

    [BindProperty]
    public TesterInput Tester { get; set; } = new();

    public RedactionSettingsView Settings { get; private set; } = null!;

    public IReadOnlyList<RedactionRuleView> Rules { get; private set; } = [];

    /// <summary>What the tester found, after a test sent without the script.</summary>
    public RedactionTestResult? TestResult { get; private set; }

    /// <summary>A rule whose change was refused, shown again as it was typed, with why.</summary>
    public RuleEdit? FailedEdit { get; private set; }

    public bool RulesFull => Rules.Count >= RedactionRule.MaxPerWorkspace;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        return await ShowAsync(session, cancellationToken);
    }

    /// <summary>PRV-03: automatic redaction, its detectors and the national ID formats.</summary>
    public async Task<IActionResult> OnPostDetectorsAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var change = new RedactionSettingsChange
        {
            Enabled = Detectors.Enabled,
            Emails = Detectors.Emails,
            Phones = Detectors.Phones,
            CardNumbers = Detectors.CardNumbers,
            Ibans = Detectors.Ibans,
            ApiKeys = Detectors.ApiKeys,
            NationalIdFormats = Detectors.NationalIdFormats,
        };
        var result = await redaction.SaveAsync(session.WorkspaceId, session.UserId, session.Role, change, cancellationToken);
        return result.Outcome switch
        {
            RedactionOutcome.Done => Saved(l["Settings saved."], "automatic"),
            RedactionOutcome.NotFound => NotFound(),
            RedactionOutcome.Forbidden => Forbid(),
            _ => Refused(result.Errors, "automatic"),
        };
    }

    /// <summary>PRV-04 (ADR 0047): whether everyone who records in the workspace with the browser extension uses strict mode.</summary>
    public async Task<IActionResult> OnPostRecordingAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await redaction.SaveAsync(session.WorkspaceId, session.UserId, session.Role, new RedactionSettingsChange { StrictMode = Recording.StrictMode }, cancellationToken);
        return result.Outcome switch
        {
            RedactionOutcome.Done => Saved(l["Settings saved."], "recording"),
            RedactionOutcome.NotFound => NotFound(),
            RedactionOutcome.Forbidden => Forbid(),
            _ => Refused(result.Errors, "recording"),
        };
    }

    /// <summary>PRV-07: what is kept of the originals, and the review time. Keeping none needs the confirmation when originals are kept.</summary>
    public async Task<IActionResult> OnPostOriginalsAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        if (Originals.ReviewDays is not { } days)
        {
            // Only this form's fields count; a number the binder could not read gets the service's own message.
            ModelState.Remove($"{nameof(Originals)}.{nameof(OriginalsInput.ReviewDays)}");
            ModelState.AddModelError($"{nameof(Originals)}.{nameof(OriginalsInput.ReviewDays)}", l["Enter a number of days from 1 to {0}.", Core.Workspaces.Workspace.MaxRedactionReviewDays]);
            return await ShowAsync(session, cancellationToken, keepOriginals: true);
        }

        var change = new RedactionSettingsChange
        {
            OriginalsPolicy = Originals.OriginalsPolicy,
            ReviewDays = days,
            DeleteOriginals = Originals.DeleteOriginals,
        };
        var result = await redaction.SaveAsync(session.WorkspaceId, session.UserId, session.Role, change, cancellationToken);
        switch (result.Outcome)
        {
            case RedactionOutcome.Done:
                var deleted = result.Value!.OriginalsDeleted;
                return Saved(deleted switch
                {
                    0 => l["Settings saved."],
                    1 => l["Settings saved. 1 original was deleted."],
                    _ => l["Settings saved. {0} originals were deleted.", deleted.ToString("N0", CultureInfo.CurrentCulture)],
                }, "originals");
            case RedactionOutcome.NotFound:
                return NotFound();
            case RedactionOutcome.Forbidden:
                return Forbid();
            default:
                AddErrors(nameof(Originals), result.Errors);
                return await ShowAsync(session, cancellationToken, keepOriginals: true);
        }
    }

    /// <summary>PRV-05: adds a rule, on.</summary>
    public async Task<IActionResult> OnPostAddRuleAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await redaction.CreateRuleAsync(session.WorkspaceId, session.UserId, session.Role, NewRule.Kind.ToString(), NewRule.Name, NewRule.Value, enabled: true, cancellationToken);
        if (result.Outcome == RedactionOutcome.Forbidden)
        {
            return Forbid();
        }

        if (!result.Succeeded)
        {
            AddErrors(nameof(NewRule), result.Errors);
            return await ShowAsync(session, cancellationToken);
        }

        return Saved(l["Rule added."], "rules");
    }

    /// <summary>PRV-05: changes a rule's name and value; refused, it is shown again as it was typed.</summary>
    public async Task<IActionResult> OnPostUpdateRuleAsync(Guid id, string? name, string? value, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await redaction.UpdateRuleAsync(session.WorkspaceId, session.UserId, session.Role, id, name ?? string.Empty, value ?? string.Empty, enabled: null, cancellationToken);
        switch (result.Outcome)
        {
            case RedactionOutcome.Done:
                return Saved(l["Rule saved."], "rules");
            case RedactionOutcome.NotFound:
                return NotFound();
            case RedactionOutcome.Forbidden:
                return Forbid();
            default:
                FailedEdit = new RuleEdit(id, name, value, result.Errors);
                return await ShowAsync(session, cancellationToken);
        }
    }

    /// <summary>PRV-05: turns a rule on or off.</summary>
    public async Task<IActionResult> OnPostEnableRuleAsync(Guid id, bool enabled, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await redaction.UpdateRuleAsync(session.WorkspaceId, session.UserId, session.Role, id, name: null, value: null, enabled, cancellationToken);
        return result.Outcome switch
        {
            RedactionOutcome.Done => Saved(enabled ? l["Rule turned on."] : l["Rule turned off."], "rules"),
            RedactionOutcome.Forbidden => Forbid(),
            _ => NotFound(),
        };
    }

    /// <summary>PRV-05: deletes a rule; what it found in guides already made stays blurred.</summary>
    public async Task<IActionResult> OnPostDeleteRuleAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await redaction.DeleteRuleAsync(session.WorkspaceId, session.UserId, session.Role, id, cancellationToken);
        return result.Outcome switch
        {
            RedactionOutcome.Done => Saved(l["Rule deleted."], "rules"),
            RedactionOutcome.Forbidden => Forbid(),
            _ => NotFound(),
        };
    }

    /// <summary>PRV-05: what would be masked in a sample, shown on the page (redaction.js does the same through the API).</summary>
    public async Task<IActionResult> OnPostTestAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await redaction.TestAsync(session.WorkspaceId, Tester.Sample, Tester.Pattern, cancellationToken);
        if (result.Succeeded)
        {
            TestResult = result.Value;
        }
        else
        {
            AddErrors(nameof(Tester), result.Errors);
        }

        return await ShowAsync(session, cancellationToken);
    }

    /// <summary>The first error the model state holds for <paramref name="key"/> (such as <c>NewRule.Value</c>), if any.</summary>
    public string? Error(string key) =>
        ModelState.TryGetValue(key, out var entry) && entry.Errors.Count > 0 ? entry.Errors[0].ErrorMessage : null;

    /// <summary>
    /// The tested sample with what would be masked marked, each with what found it: every piece of the sample is
    /// written as encoded text, never as markup.
    /// </summary>
    public IHtmlContent Highlight(RedactionTestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var html = new HtmlContentBuilder();
        foreach (var segment in result.Segments)
        {
            if (segment.Kind is not { } kind)
            {
                html.Append(segment.Text);
                continue;
            }

            var label = l.Found(kind, segment.Detail, segment.RuleName);
            var mark = new TagBuilder("mark");
            mark.AddCssClass("redaction-match");
            mark.Attributes["title"] = label;
            mark.Attributes["data-kind"] = kind.ToString();
            mark.InnerHtml.Append(segment.Text);
            var hint = new TagBuilder("span");
            hint.AddCssClass("visually-hidden");
            hint.InnerHtml.Append(" (" + label + ")");
            html.AppendHtml(mark).AppendHtml(hint);
        }

        return html;
    }

    private async Task<IActionResult> ShowAsync(WorkspaceSession session, CancellationToken cancellationToken, bool keepOriginals = false)
    {
        if (await redaction.GetAsync(session.WorkspaceId, cancellationToken) is not { } settings)
        {
            return NotFound();
        }

        Settings = settings;
        Rules = await redaction.ListRulesAsync(session.WorkspaceId, cancellationToken);
        var detection = settings.Detection;
        Detectors = new DetectorsInput
        {
            Enabled = detection.Enabled,
            Emails = detection.Emails,
            Phones = detection.Phones,
            CardNumbers = detection.CardNumbers,
            Ibans = detection.Ibans,
            ApiKeys = detection.ApiKeys,
            NationalIdFormats = [.. detection.NationalIdFormats],
        };
        Recording = new RecordingInput { StrictMode = detection.StrictMode };
        if (!keepOriginals)
        {
            Originals = new OriginalsInput { OriginalsPolicy = settings.OriginalsPolicy, ReviewDays = settings.ReviewDays };
        }

        return Page();
    }

    private RedirectToPageResult Saved(string message, string section)
    {
        TempData["StatusMessage"] = message;
        return RedirectToPage(null, null, section);
    }

    private RedirectToPageResult Refused(IReadOnlyDictionary<string, string> errors, string section)
    {
        TempData["ErrorMessage"] = errors.Values.FirstOrDefault();
        return RedirectToPage(null, null, section);
    }

    /// <summary>The service's errors, named as the API names its fields (<c>reviewDays</c>), under this form's input (<c>Originals.ReviewDays</c>).</summary>
    private void AddErrors(string input, IReadOnlyDictionary<string, string> errors)
    {
        foreach (var (field, error) in errors)
        {
            ModelState.AddModelError(field.Length == 0 ? input : $"{input}.{char.ToUpperInvariant(field[0])}{field[1..]}", error);
        }
    }
}

/// <summary>PRV-03: the automatic redaction form. An unticked box is not sent, so each value starts off.</summary>
public sealed class DetectorsInput
{
    public bool Enabled { get; set; }

    public bool Emails { get; set; }

    public bool Phones { get; set; }

    public bool CardNumbers { get; set; }

    public bool Ibans { get; set; }

    public bool ApiKeys { get; set; }

    public List<string> NationalIdFormats { get; set; } = [];
}

/// <summary>PRV-04: the browser recording form. An unticked box is not sent, so strict mode starts off.</summary>
public sealed class RecordingInput
{
    public bool StrictMode { get; set; }
}

/// <summary>PRV-07: the originals form.</summary>
public sealed class OriginalsInput
{
    public OriginalsPolicy OriginalsPolicy { get; set; }

    public int? ReviewDays { get; set; }

    /// <summary>The person confirmed that keeping no original deletes the originals kept now.</summary>
    public bool DeleteOriginals { get; set; }
}

/// <summary>PRV-05: a new rule.</summary>
public sealed class RuleInput
{
    public RedactionRuleKind Kind { get; set; } = RedactionRuleKind.Pattern;

    public string? Name { get; set; }

    public string? Value { get; set; }
}

/// <summary>PRV-05: the tester: a sample, and a pattern to try on its own (or none, for the saved detectors and rules).</summary>
public sealed class TesterInput
{
    public string? Sample { get; set; }

    public string? Pattern { get; set; }
}

/// <summary>A rule's refused change: what was typed, and why (by field: <c>name</c>, <c>value</c>).</summary>
public sealed record RuleEdit(Guid Id, string? Name, string? Value, IReadOnlyDictionary<string, string> Errors);
