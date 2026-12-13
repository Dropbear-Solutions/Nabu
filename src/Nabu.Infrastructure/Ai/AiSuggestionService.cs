using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Ai;
using Nabu.Core.Common;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;

namespace Nabu.Infrastructure.Ai;

/// <summary>What a person asks the AI to suggest for a guide (AI-02 to AI-05).</summary>
public enum AiSuggestionRequest
{
    /// <summary>AI-02: better instructions for the steps.</summary>
    StepText,

    /// <summary>AI-03: a title, description and summary.</summary>
    Overview,

    /// <summary>AI-05: tips, warnings and prerequisites.</summary>
    Tips,

    /// <summary>AI-04: names for the controls of steps flagged "label unknown", read from their screenshots.</summary>
    ControlLabels,
}

/// <summary>A suggestion as the editor shows it: what it would change, and the change word by word.</summary>
public sealed record AiSuggestionView(
    Guid Id,
    Guid BatchId,
    AiSuggestionKind Kind,
    Guid? StepId,
    int? StepNumber,
    string? Before,
    string After,
    IReadOnlyList<DiffSpan> Diff,
    bool Stale,
    DateTime CreatedUtc);

/// <summary>The suggestions a request made, or why it made none.</summary>
public sealed record AiSuggestResult(IReadOnlyList<AiSuggestionView> Suggestions, string? Error, AiStatus? Status, string? Note = null)
{
    public bool Succeeded => Error is null;
}

/// <summary>What accepting or rejecting a suggestion did.</summary>
public enum AiDecisionOutcome
{
    Done,
    NotFound,

    /// <summary>Already decided, or what it would change has changed since (the message says which).</summary>
    Conflict,

    /// <summary>The change was refused (the message says why).</summary>
    Invalid,
}

public sealed record AiDecisionResult(AiDecisionOutcome Outcome, string? Error = null, int? VersionNumber = null);

/// <summary>
/// AI-02 to AI-05 (ADR 0062): asks the AI about a guide and keeps what it suggests as <see cref="AiSuggestion"/> rows.
/// Nothing in the guide changes until someone who can edit it accepts a suggestion; accepting the first of a request
/// keeps a version of the guide first (EDT-12), and a suggestion whose text has changed since cannot be accepted. The
/// AI gets only masked text and flattened, cropped screenshots (AI-08, through <see cref="AiGateway"/>), in the
/// guide's language (L10N-03).
/// </summary>
public sealed class AiSuggestionService(
    NabuDbContext db,
    AiGateway gateway,
    AiInputs inputs,
    AiSettingsService settings,
    StepService steps,
    GuideService guides,
    VersionService versions,
    RichTextSanitizer sanitizer,
    TimeProvider time,
    IStringLocalizer l)
{
    /// <summary>The most steps sent in one request; a longer guide is improved a part at a time.</summary>
    public const int MaxSteps = 100;

    /// <summary>AI-04: the most screenshots read in one request (each is a call of its own).</summary>
    public const int MaxControlLabels = 10;

    /// <summary>The longest instruction sent for one step.</summary>
    private const int MaxSentText = 1000;

    private static readonly JsonSerializerOptions PromptJson = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Whether AI can be used for this workspace now, and if not, why.</summary>
    public Task<AiStatus> StatusAsync(Guid workspaceId, CancellationToken cancellationToken) => settings.StatusAsync(workspaceId, cancellationToken);

    /// <summary>
    /// Asks for suggestions of one kind. Earlier suggestions of that kind that nobody decided on are replaced. For
    /// <see cref="AiSuggestionRequest.StepText"/> and <see cref="AiSuggestionRequest.ControlLabels"/>,
    /// <paramref name="stepIds"/> limits the request to those steps.
    /// </summary>
    public async Task<AiSuggestResult> SuggestAsync(GuideAccess access, AiSuggestionRequest request, IReadOnlyCollection<Guid>? stepIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return new AiSuggestResult([], l["You cannot edit this guide."], null);
        }

        var guide = access.Guide;
        var rows = await RowsAsync(guide.Id, cancellationToken);
        var masker = await inputs.MaskerAsync(guide.WorkspaceId, cancellationToken);
        var batch = Guid.CreateVersion7();
        return request switch
        {
            AiSuggestionRequest.StepText => await StepTextAsync(access, rows, stepIds, masker, batch, cancellationToken),
            AiSuggestionRequest.Overview => await OverviewAsync(access, rows, masker, batch, cancellationToken),
            AiSuggestionRequest.Tips => await TipsAsync(access, rows, masker, batch, cancellationToken),
            AiSuggestionRequest.ControlLabels => await ControlLabelsAsync(access, rows, stepIds, masker, batch, cancellationToken),
            _ => new AiSuggestResult([], l["Unknown suggestion."], null),
        };
    }

    /// <summary>The guide's suggestions nobody has decided on yet, oldest request first.</summary>
    public async Task<IReadOnlyList<AiSuggestionView>> PendingAsync(Guide guide, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        var pending = await db.AiSuggestions.AsNoTracking()
            .Where(s => s.GuideId == guide.Id && s.Status == AiSuggestionStatus.Pending)
            .OrderBy(s => s.CreatedUtc).ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);
        if (pending.Count == 0)
        {
            return [];
        }

        var rows = await RowsAsync(guide.Id, cancellationToken);
        return [.. pending.Select(s => View(s, guide, rows))];
    }

    /// <summary>
    /// Applies a suggestion: keeps a version of the guide first when it is the first of its request to be accepted,
    /// then changes the guide as an edit by <see cref="GuideAccess.UserId"/> would.
    /// </summary>
    public async Task<AiDecisionResult> AcceptAsync(GuideAccess access, Guid suggestionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return new AiDecisionResult(AiDecisionOutcome.Invalid, l["You cannot edit this guide."]);
        }

        var guide = access.Guide;
        var suggestion = await db.AiSuggestions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == suggestionId && s.GuideId == guide.Id, cancellationToken);
        if (suggestion is null)
        {
            return new AiDecisionResult(AiDecisionOutcome.NotFound);
        }

        if (suggestion.Status != AiSuggestionStatus.Pending)
        {
            return new AiDecisionResult(AiDecisionOutcome.Conflict, l["This suggestion was already accepted or rejected."]);
        }

        var rows = await RowsAsync(guide.Id, cancellationToken);
        if (View(suggestion, guide, rows).Stale)
        {
            return new AiDecisionResult(AiDecisionOutcome.Conflict, l["What this suggestion would change has been edited since. Ask for a new suggestion."]);
        }

        var firstOfBatch = !await db.AiSuggestions.AnyAsync(s => s.BatchId == suggestion.BatchId && s.Status == AiSuggestionStatus.Accepted, cancellationToken);

        // Claimed first, so two people accepting it at once apply it once.
        if (await DecideAsync(suggestion.Id, AiSuggestionStatus.Accepted, access.UserId, cancellationToken) == 0)
        {
            return new AiDecisionResult(AiDecisionOutcome.Conflict, l["This suggestion was already accepted or rejected."]);
        }

        int? versionNumber = null;
        if (firstOfBatch)
        {
            versionNumber = (await versions.CreateAsync(guide.Id, GuideVersionKind.BeforeAiChange, null, access.UserId, null, cancellationToken))?.Number;
        }

        var error = await ApplyAsync(access, suggestion, rows, cancellationToken);
        if (error is not null)
        {
            await db.AiSuggestions.Where(s => s.Id == suggestion.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, AiSuggestionStatus.Pending).SetProperty(s => s.DecidedByUserId, (Guid?)null).SetProperty(s => s.DecidedUtc, (DateTime?)null), cancellationToken);
            return error;
        }

        return new AiDecisionResult(AiDecisionOutcome.Done, VersionNumber: versionNumber);
    }

    /// <summary>Turns a suggestion down; the guide does not change.</summary>
    public async Task<AiDecisionResult> RejectAsync(GuideAccess access, Guid suggestionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return new AiDecisionResult(AiDecisionOutcome.Invalid, l["You cannot edit this guide."]);
        }

        var exists = await db.AiSuggestions.AnyAsync(s => s.Id == suggestionId && s.GuideId == access.Guide.Id, cancellationToken);
        if (!exists)
        {
            return new AiDecisionResult(AiDecisionOutcome.NotFound);
        }

        return await DecideAsync(suggestionId, AiSuggestionStatus.Rejected, access.UserId, cancellationToken) == 0
            ? new AiDecisionResult(AiDecisionOutcome.Conflict, l["This suggestion was already accepted or rejected."])
            : new AiDecisionResult(AiDecisionOutcome.Done);
    }

    /// <summary>Turns down every suggestion of the guide nobody has decided on; how many there were.</summary>
    public async Task<int> RejectAllAsync(GuideAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        if (!access.CanEdit)
        {
            return 0;
        }

        var now = Now;
        return await db.AiSuggestions.Where(s => s.GuideId == access.Guide.Id && s.Status == AiSuggestionStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, AiSuggestionStatus.Rejected).SetProperty(s => s.DecidedByUserId, access.UserId).SetProperty(s => s.DecidedUtc, now), cancellationToken);
    }

    private Task<int> DecideAsync(Guid id, AiSuggestionStatus status, Guid userId, CancellationToken cancellationToken)
    {
        var now = Now;
        return db.AiSuggestions.Where(s => s.Id == id && s.Status == AiSuggestionStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, status).SetProperty(s => s.DecidedByUserId, userId).SetProperty(s => s.DecidedUtc, now), cancellationToken);
    }

    private async Task<AiDecisionResult?> ApplyAsync(GuideAccess access, AiSuggestion suggestion, IReadOnlyList<Row> rows, CancellationToken cancellationToken)
    {
        switch (suggestion.Kind)
        {
            case AiSuggestionKind.StepText or AiSuggestionKind.ControlLabel:
            {
                var row = rows.Single(r => r.Id == suggestion.StepId);
                return Step(await steps.UpdateAsync(access, row.Id, new StepChanges(InstructionHtml: suggestion.After), row.RowVersion, cancellationToken));
            }

            case AiSuggestionKind.Title or AiSuggestionKind.Description:
            {
                var changes = suggestion.Kind == AiSuggestionKind.Title ? new GuideChanges(Title: suggestion.After) : new GuideChanges(DescriptionHtml: suggestion.After);
                var result = await guides.UpdateAsync(access, changes, access.Guide.RowVersion, cancellationToken);
                return result.Status switch
                {
                    ChangeStatus.Saved => null,
                    ChangeStatus.Invalid => new AiDecisionResult(AiDecisionOutcome.Invalid, result.Error),
                    _ => new AiDecisionResult(AiDecisionOutcome.Conflict, l["Someone else changed this guide. Reload it and try again."]),
                };
            }

            default:
            {
                var style = suggestion.Kind switch
                {
                    AiSuggestionKind.Tip => CalloutStyle.Tip,
                    AiSuggestionKind.Warning => CalloutStyle.Warning,
                    _ => CalloutStyle.Note,
                };
                return Step(await steps.InsertAsync(access, new NewStep(suggestion.StepId, suggestion.After, StepKind.Callout, style), cancellationToken));
            }
        }

        AiDecisionResult? Step(StepResult result) => result.Outcome switch
        {
            StepOutcome.Saved => null,
            StepOutcome.NotFound => new AiDecisionResult(AiDecisionOutcome.Conflict, l["The step this suggestion is for has been deleted."]),
            StepOutcome.Invalid => new AiDecisionResult(AiDecisionOutcome.Invalid, result.Error),
            _ => new AiDecisionResult(AiDecisionOutcome.Conflict, result.Error ?? l["Someone else changed this guide. Reload it and try again."]),
        };
    }

    private async Task<AiSuggestResult> StepTextAsync(GuideAccess access, IReadOnlyList<Row> rows, IReadOnlyCollection<Guid>? stepIds, AiMasker masker, Guid batch, CancellationToken cancellationToken)
    {
        var chosen = rows.Where(r => r.Number is not null && (stepIds is null || stepIds.Contains(r.Id))).ToList();
        if (chosen.Count == 0)
        {
            return new AiSuggestResult([], l["This guide has no steps to improve."], null);
        }

        var note = chosen.Count > MaxSteps ? l["Only the first {0} steps were sent. Select the steps you want improved to send others.", MaxSteps].Value : null;
        chosen = [.. chosen.Take(MaxSteps)];
        var numbers = chosen.Select(r => r.Number!.Value).ToHashSet();
        var answer = await gateway.AskAsync<StepTextAnswer>(
            Ask(access, masker, AiFeature.StepText, AiPrompts.StepText, new()
            {
                ["title"] = masker.Text(access.Guide.Title),
                ["steps"] = StepsJson(chosen, masker),
            }),
            a => a.Check(numbers),
            cancellationToken);
        if (answer.Value is not { } value)
        {
            return new AiSuggestResult([], answer.Error, answer.Status);
        }

        await ReplacePendingAsync(access.Guide.Id, [AiSuggestionKind.StepText, AiSuggestionKind.ControlLabel], [.. chosen.Select(r => r.Id)], cancellationToken);
        List<AiSuggestion> made = [];
        foreach (var item in value.Steps ?? [])
        {
            var row = chosen.Single(r => r.Number == item.Number);
            // EDT-07 (ADR 0077): the AI rewords what the step says; callouts inside the step stay as they are.
            var html = sanitizer.Sanitize(AiMarkup.ToHtml(item.Text)).Html + Callouts.Split(row.Html).Callouts;
            if (!string.Equals(html, row.Html, StringComparison.Ordinal))
            {
                made.Add(New(access, batch, AiSuggestionKind.StepText, row.Id, row.Html, html));
            }
        }

        return await SaveAsync(access, made, rows, answer.Status, note, cancellationToken);
    }

    private async Task<AiSuggestResult> OverviewAsync(GuideAccess access, IReadOnlyList<Row> rows, AiMasker masker, Guid batch, CancellationToken cancellationToken)
    {
        var guide = access.Guide;
        var answer = await gateway.AskAsync<GuideOverviewAnswer>(
            Ask(access, masker, AiFeature.TitleAndDescription, AiPrompts.GuideOverview, new()
            {
                ["title"] = masker.Text(guide.Title),
                ["description"] = masker.Text(guide.DescriptionText),
                ["steps"] = StepsJson([.. rows.Where(r => r.Number is not null).Take(MaxSteps)], masker),
            }),
            a => a.Check(),
            cancellationToken);
        if (answer.Value is not { } value)
        {
            return new AiSuggestResult([], answer.Error, answer.Status);
        }

        await ReplacePendingAsync(guide.Id, [AiSuggestionKind.Title, AiSuggestionKind.Description, AiSuggestionKind.Summary], null, cancellationToken);
        List<AiSuggestion> made = [];
        var title = AiMarkup.ToPlain(value.Title);
        if (!string.Equals(title, guide.Title, StringComparison.Ordinal))
        {
            made.Add(New(access, batch, AiSuggestionKind.Title, null, guide.Title, title));
        }

        if (!string.IsNullOrWhiteSpace(value.Description))
        {
            var description = sanitizer.Sanitize(AiMarkup.ToHtml(value.Description)).Html;
            if (!string.Equals(description, guide.DescriptionHtml, StringComparison.Ordinal))
            {
                made.Add(New(access, batch, AiSuggestionKind.Description, null, guide.DescriptionHtml, description));
            }
        }

        if (!string.IsNullOrWhiteSpace(value.Summary))
        {
            made.Add(New(access, batch, AiSuggestionKind.Summary, null, null, sanitizer.Sanitize(AiMarkup.ToHtml(value.Summary)).Html));
        }

        return await SaveAsync(access, made, rows, answer.Status, null, cancellationToken);
    }

    private async Task<AiSuggestResult> TipsAsync(GuideAccess access, IReadOnlyList<Row> rows, AiMasker masker, Guid batch, CancellationToken cancellationToken)
    {
        var numbered = rows.Where(r => r.Number is not null).Take(MaxSteps).ToList();
        if (numbered.Count == 0)
        {
            return new AiSuggestResult([], l["This guide has no steps yet."], null);
        }

        var answer = await gateway.AskAsync<TipsAnswer>(
            Ask(access, masker, AiFeature.Tips, AiPrompts.Tips, new()
            {
                ["title"] = masker.Text(access.Guide.Title),
                ["steps"] = StepsJson(numbered, masker),
            }),
            a => a.Check(numbered.Count),
            cancellationToken);
        if (answer.Value is not { } value)
        {
            return new AiSuggestResult([], answer.Error, answer.Status);
        }

        await ReplacePendingAsync(access.Guide.Id, [AiSuggestionKind.Tip, AiSuggestionKind.Warning, AiSuggestionKind.Prerequisite], null, cancellationToken);
        string Html(string? text) => sanitizer.Sanitize(AiMarkup.ToHtml(text)).Html;
        Guid After(int number) => numbered.Single(r => r.Number == number).Id;
        List<AiSuggestion> made =
        [
            .. (value.Prerequisites ?? []).Take(TipsAnswer.MaxEach).Select(p => New(access, batch, AiSuggestionKind.Prerequisite, null, null, Html(p))),
            .. (value.Tips ?? []).Take(TipsAnswer.MaxEach).Select(t => New(access, batch, AiSuggestionKind.Tip, After(t.AfterStep), null, Html(t.Text))),
            .. (value.Warnings ?? []).Take(TipsAnswer.MaxEach).Select(w => New(access, batch, AiSuggestionKind.Warning, After(w.AfterStep), null, Html(w.Text))),
        ];
        return await SaveAsync(access, made, rows, answer.Status, null, cancellationToken);
    }

    private async Task<AiSuggestResult> ControlLabelsAsync(GuideAccess access, IReadOnlyList<Row> rows, IReadOnlyCollection<Guid>? stepIds, AiMasker masker, Guid batch, CancellationToken cancellationToken)
    {
        // AI-04: only steps the generator could not name (GEN-02), with a screenshot to read.
        var flaggedIds = rows.Where(r => r.Number is not null && r.NeedsReview && r.HasImage && (stepIds is null || stepIds.Contains(r.Id))).Select(r => r.Id).ToList();
        if (flaggedIds.Count == 0)
        {
            return new AiSuggestResult([], l["No step with a screenshot is marked \"label unknown\"."], null);
        }

        var note = flaggedIds.Count > MaxControlLabels ? l["Only the first {0} steps were read. Ask again for the others.", MaxControlLabels].Value : null;
        flaggedIds = [.. flaggedIds.Take(MaxControlLabels)];
        var flagged = await db.Steps.AsNoTracking().Where(s => flaggedIds.Contains(s.Id)).ToListAsync(cancellationToken);
        List<AiSuggestion> made = [];
        AiStatus? status = null;
        string? error = null;
        var unknown = 0;
        foreach (var step in flagged.OrderBy(s => s.SortOrder))
        {
            var image = await inputs.AroundTargetAsync(step, cancellationToken);
            if (image is null)
            {
                continue;
            }

            var answer = await gateway.AskAsync<ControlLabelAnswer>(
                Ask(access, masker, AiFeature.ControlLabels, AiPrompts.ControlLabel, new()
                {
                    ["action"] = masker.Text(Describe(step)),
                    ["text"] = masker.Text(TextWithoutCallouts(step.InstructionHtml, step.InstructionText)),
                    ["page"] = masker.Text(step.PageTitle),
                }, [image]),
                a => a.Check(),
                cancellationToken);
            status = answer.Status ?? status;
            if (answer.Value is not { } value)
            {
                // The first failure (AI off, limit reached, no answer) ends the request: the rest would fail too.
                error = answer.Error;
                break;
            }

            if (string.IsNullOrWhiteSpace(value.Label))
            {
                unknown++;
                continue;
            }

            var html = sanitizer.Sanitize(AiMarkup.ToHtml(value.Text)).Html + Callouts.Split(step.InstructionHtml).Callouts;
            if (!string.Equals(html, step.InstructionHtml, StringComparison.Ordinal))
            {
                made.Add(New(access, batch, AiSuggestionKind.ControlLabel, step.Id, step.InstructionHtml, html));
            }
        }

        if (made.Count == 0 && error is not null)
        {
            return new AiSuggestResult([], error, status);
        }

        if (made.Count > 0)
        {
            await ReplacePendingAsync(access.Guide.Id, [AiSuggestionKind.StepText, AiSuggestionKind.ControlLabel], [.. made.Select(m => m.StepId!.Value)], cancellationToken);
        }

        if (unknown > 0)
        {
            note = string.Join(' ', new[] { note, l["The AI could not tell what was clicked in {0} of the screenshots.", unknown].Value }.Where(n => n is not null));
        }

        return await SaveAsync(access, made, rows, status, error ?? note, cancellationToken);
    }

    /// <summary>What the recorder saw, without what it captured of the element's text (the instruction has that).</summary>
    private static string Describe(Step step)
    {
        var parts = new List<string> { step.ActionType.ToString() };
        if (step.TargetJson is { Length: > 0 } json)
        {
            try
            {
                using var target = JsonDocument.Parse(json);
                foreach (var name in new[] { "tag", "role", "inputType" })
                {
                    if (target.RootElement.ValueKind == JsonValueKind.Object && target.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        parts.Add($"{name}: {value.GetString()}");
                    }
                }
            }
            catch (JsonException)
            {
                // Only the action, then.
            }
        }

        return string.Join(", ", parts);
    }

    private static AiAsk Ask(GuideAccess access, AiMasker masker, AiFeature feature, string prompt, Dictionary<string, AiText> values, IReadOnlyList<AiImage>? images = null)
    {
        // L10N-03: answers in the guide's language.
        values["language"] = masker.Text(AiMarkup.LanguageName(access.Guide.Language));
        return new AiAsk(access.Guide.WorkspaceId, access.UserId, feature, prompt, values, images ?? []);
    }

    /// <summary>The steps as the prompts take them: number, action, page title and text, every value masked.</summary>
    private AiText StepsJson(IEnumerable<Row> rows, AiMasker masker)
    {
        var items = rows.Select(r => new
        {
            number = r.Number,
            action = r.Action.ToString(),
            page = masker.Text(r.PageTitle).Value,
            text = masker.Text(Shorten(TextWithoutCallouts(r.Html, r.Text))).Value,
        });
        return masker.Text(JsonSerializer.Serialize(items, PromptJson));

        static string Shorten(string text) => text.Length > MaxSentText ? text[..MaxSentText] : text;
    }

    /// <summary>
    /// EDT-07 (ADR 0077): what a step says, without the callouts inside it, which a new wording keeps as they are
    /// (so the AI does not fold them into the step's sentence).
    /// </summary>
    private string TextWithoutCallouts(string html, string text)
    {
        var (said, callouts) = Callouts.Split(html);
        return callouts.Length == 0 ? text : sanitizer.ToText(said);
    }

    private AiSuggestion New(GuideAccess access, Guid batch, AiSuggestionKind kind, Guid? stepId, string? before, string after) => new()
    {
        WorkspaceId = access.Guide.WorkspaceId,
        GuideId = access.Guide.Id,
        BatchId = batch,
        StepId = stepId,
        Kind = kind,
        Before = before,
        After = after.Length > AiSuggestion.TextMaxLength ? after[..AiSuggestion.TextMaxLength] : after,
        Status = AiSuggestionStatus.Pending,
        CreatedByUserId = access.UserId,
        CreatedUtc = Now,
    };

    private async Task ReplacePendingAsync(Guid guideId, AiSuggestionKind[] kinds, IReadOnlyCollection<Guid>? stepIds, CancellationToken cancellationToken) =>
        await db.AiSuggestions
            .Where(s => s.GuideId == guideId && s.Status == AiSuggestionStatus.Pending && kinds.Contains(s.Kind) && (stepIds == null || (s.StepId != null && stepIds.Contains(s.StepId.Value))))
            .ExecuteDeleteAsync(cancellationToken);

    private async Task<AiSuggestResult> SaveAsync(GuideAccess access, List<AiSuggestion> made, IReadOnlyList<Row> rows, AiStatus? status, string? note, CancellationToken cancellationToken)
    {
        db.AiSuggestions.AddRange(made);
        await db.SaveChangesAsync(cancellationToken);
        if (made.Count == 0)
        {
            note ??= l["The AI had nothing to suggest."];
        }

        return new AiSuggestResult([.. made.Select(s => View(s, access.Guide, rows))], null, status, note);
    }

    private AiSuggestionView View(AiSuggestion suggestion, Guide guide, IReadOnlyList<Row> rows)
    {
        var row = suggestion.StepId is { } stepId ? rows.FirstOrDefault(r => r.Id == stepId) : null;
        var stale = suggestion.Kind switch
        {
            AiSuggestionKind.StepText or AiSuggestionKind.ControlLabel => row is null || !string.Equals(row.Html, suggestion.Before, StringComparison.Ordinal),
            AiSuggestionKind.Title => !string.Equals(guide.Title, suggestion.Before, StringComparison.Ordinal),
            AiSuggestionKind.Description => !string.Equals(guide.DescriptionHtml, suggestion.Before, StringComparison.Ordinal),
            AiSuggestionKind.Tip or AiSuggestionKind.Warning => row is null,
            _ => false,
        };
        var before = suggestion.Kind == AiSuggestionKind.Title ? suggestion.Before ?? string.Empty : sanitizer.ToText(suggestion.Before);
        var after = suggestion.Kind == AiSuggestionKind.Title ? suggestion.After : sanitizer.ToText(suggestion.After);
        return new AiSuggestionView(
            suggestion.Id,
            suggestion.BatchId,
            suggestion.Kind,
            suggestion.StepId,
            row?.Number,
            suggestion.Before,
            suggestion.After,
            VersionComparer.Words(before, after).Spans,
            stale,
            suggestion.CreatedUtc);
    }

    /// <summary>A row of the guide as suggestions need it: its number (steps only), text and row version.</summary>
    private sealed record Row(Guid Id, int? Number, StepActionType Action, string Html, string Text, string? PageTitle, bool NeedsReview, bool HasImage, byte[] RowVersion);

    private async Task<IReadOnlyList<Row>> RowsAsync(Guid guideId, CancellationToken cancellationToken)
    {
        var stored = await db.Steps.AsNoTracking()
            .Where(s => s.GuideId == guideId && s.DeletedUtc == null)
            .OrderBy(s => s.SortOrder)
            .Select(s => new { s.Id, s.Kind, s.ActionType, s.InstructionHtml, s.InstructionText, s.PageTitle, s.NeedsReview, HasImage = s.ImageBlobKey != null, s.RowVersion })
            .ToListAsync(cancellationToken);
        var numbers = StepNumbers.Of(stored.Select(s => s.Kind));
        return [.. stored.Select((s, i) => new Row(s.Id, numbers[i], s.ActionType, s.InstructionHtml, s.InstructionText, s.PageTitle, s.NeedsReview, s.HasImage, s.RowVersion))];
    }
}
