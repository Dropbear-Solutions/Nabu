using Microsoft.EntityFrameworkCore;
using Nabu.Core.Guides;
using Nabu.Core.Privacy;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Privacy;

/// <summary>
/// PRV-03 and PRV-07: a workspace's redaction choices: the detectors to run (null when automatic redaction is off),
/// what it keeps of originals, and how long redactions can be reviewed before they are flattened.
/// </summary>
public sealed record WorkspaceRedaction(DetectionOptions? Detection, OriginalsPolicy Originals, int ReviewDays)
{
    /// <summary>PRV-06: <paramref name="text"/> with what the detectors find masked; unchanged when redaction is off.</summary>
    public string? Mask(string? text) => Detection is null || string.IsNullOrEmpty(text) ? text : SensitiveText.MaskText(text, Detection);
}

/// <summary>
/// PRV-03, PRV-06 and PRV-10 (ADR 0042): finds sensitive text in screenshots (OCR on the server, then the detectors) and
/// masks it in step text. A screenshot is checked before its guide or step is saved, so its unredacted pixels are never
/// served to anyone but the workspace's Owners and Admins (ADR 0043).
/// </summary>
public sealed class RedactionService(NabuDbContext db, IOcrEngine ocr)
{
    public bool OcrAvailable => ocr.IsAvailable;

    public async Task<WorkspaceRedaction> ForWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.Id == workspaceId)
            .Select(w => new { w.RedactionSettingsJson, w.OriginalsPolicy, w.RedactionReviewDays })
            .SingleAsync(cancellationToken);
        var patterns = await db.RedactionRules.AsNoTracking()
            .Where(r => r.WorkspaceId == workspaceId && r.Kind == RedactionRuleKind.Pattern && r.Enabled)
            .OrderBy(r => r.CreatedUtc)
            .Select(r => new CustomPattern(r.Id, r.Value))
            .ToListAsync(cancellationToken);
        var settings = RedactionSettings.Parse(workspace.RedactionSettingsJson);
        return new WorkspaceRedaction(settings.ToOptions(patterns), workspace.OriginalsPolicy, workspace.RedactionReviewDays);
    }

    /// <summary>
    /// PRV-04, PRV-05 and CAP-16 (ADR 0047): what the workspace asks of the recorders that record into it: strict mode,
    /// the detectors, and its enabled patterns, selectors, window and control names and blocked and allowed sites,
    /// oldest first.
    /// Null when the workspace does not exist.
    /// </summary>
    public async Task<RecordingPolicy?> RecordingPolicyAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.Id == workspaceId)
            .Select(w => new { w.RedactionSettingsJson })
            .SingleOrDefaultAsync(cancellationToken);
        if (workspace is null)
        {
            return null;
        }

        var rules = await db.RedactionRules.AsNoTracking()
            .Where(r => r.WorkspaceId == workspaceId && r.Enabled)
            .OrderBy(r => r.CreatedUtc).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.Kind, r.Value })
            .ToListAsync(cancellationToken);
        List<string> Values(RedactionRuleKind kind) => [.. rules.Where(r => r.Kind == kind).Select(r => r.Value).Distinct(StringComparer.Ordinal)];

        var settings = RedactionSettings.Parse(workspace.RedactionSettingsJson);
        return new RecordingPolicy(
            settings.StrictMode,
            settings,
            [.. rules.Where(r => r.Kind == RedactionRuleKind.Pattern).Select(r => new CustomPattern(r.Id, r.Value))],
            Values(RedactionRuleKind.CssSelector),
            Values(RedactionRuleKind.WindowName),
            Values(RedactionRuleKind.BlockedSite),
            Values(RedactionRuleKind.AllowedSite))
        {
            ControlNames = Values(RedactionRuleKind.ControlName),
        };
    }

    /// <summary>The regions to blur in a screenshot, each waiting for review; none when redaction or OCR is off.</summary>
    public async Task<IReadOnlyList<Redaction>> DetectAsync(byte[] image, int width, int height, WorkspaceRedaction redaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redaction);
        if (redaction.Detection is not { } options || await ocr.ReadAsync(image, cancellationToken) is not { } lines)
        {
            return [];
        }

        return [.. OcrLayout.Detect(lines, options, width, height).Select(r => new Redaction(Guid.NewGuid(), r.Box, r.Kind, r.Detail))];
    }
}
