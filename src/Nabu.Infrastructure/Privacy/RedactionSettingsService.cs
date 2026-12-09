using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Nabu.Core.Events;
using Nabu.Core.Privacy;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Privacy;

/// <summary>PRV-03 and PRV-07: a workspace's redaction settings, as its Owners and Admins see them.</summary>
/// <param name="Detection">The detectors, and whether automatic redaction is on at all.</param>
/// <param name="OriginalsKept">How many screenshots keep their original now: what keeping none would delete.</param>
/// <param name="OcrAvailable">Whether this server reads screenshots (PRV-10); without it only step text is masked.</param>
/// <param name="Rules">How many rules the workspace has, at most <see cref="RedactionRule.MaxPerWorkspace"/>.</param>
public sealed record RedactionSettingsView(RedactionSettings Detection, OriginalsPolicy OriginalsPolicy, int ReviewDays, int OriginalsKept, bool OcrAvailable, int Rules);

/// <summary>PRV-05: one of a workspace's own rules.</summary>
public sealed record RedactionRuleView(Guid Id, RedactionRuleKind Kind, string Name, string Value, bool Enabled, DateTime CreatedUtc, DateTime UpdatedUtc)
{
    public static RedactionRuleView From(RedactionRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new(rule.Id, rule.Kind, rule.Name, rule.Value, rule.Enabled, rule.CreatedUtc, rule.UpdatedUtc);
    }
}

/// <summary>
/// PRV-03 and PRV-07: what an Owner or Admin changes; whatever is left null stays as it is. Keeping no original deletes
/// the originals kept so far, so it needs <see cref="DeleteOriginals"/> whenever there are any.
/// </summary>
public sealed record RedactionSettingsChange
{
    /// <summary>Automatic redaction as a whole: off, nothing is found in screenshots or masked in step text.</summary>
    public bool? Enabled { get; init; }

    public bool? Emails { get; init; }

    public bool? Phones { get; init; }

    public bool? CardNumbers { get; init; }

    public bool? Ibans { get; init; }

    public bool? ApiKeys { get; init; }

    /// <summary>The national ID formats to look for (names from <see cref="NationalIds.Formats"/>); none turns them off.</summary>
    public IReadOnlyList<string>? NationalIdFormats { get; init; }

    public OriginalsPolicy? OriginalsPolicy { get; init; }

    public int? ReviewDays { get; init; }

    /// <summary>PRV-04 (ADR 0047): whether everyone who records in the workspace with the browser extension uses strict mode.</summary>
    public bool? StrictMode { get; init; }

    /// <summary>PRV-07: the person confirmed that keeping no original deletes the originals kept now, for good.</summary>
    public bool DeleteOriginals { get; init; }
}

/// <summary>What saving redaction settings did: whether anything changed, and how many kept originals that deleted.</summary>
public sealed record SavedRedactionSettings(bool Changed, int OriginalsDeleted);

public enum RedactionOutcome
{
    Done,
    NotFound,
    Refused,
    Forbidden,
}

/// <summary>
/// The outcome of a redaction command, with its value when it is done. When it is refused, <see cref="Errors"/> says why
/// for each field, named as the API names it (<c>reviewDays</c>, <c>value</c>); an empty name is about the request as a whole.
/// </summary>
public sealed record RedactionResult<T>(RedactionOutcome Outcome, T? Value, IReadOnlyDictionary<string, string> Errors)
{
    public bool Succeeded => Outcome == RedactionOutcome.Done;
}

internal static class RedactionResult
{
    private static readonly IReadOnlyDictionary<string, string> NoErrors = new Dictionary<string, string>();

    public static RedactionResult<T> Done<T>(T value) => new(RedactionOutcome.Done, value, NoErrors);

    public static RedactionResult<T> NotFound<T>() => new(RedactionOutcome.NotFound, default, NoErrors);

    public static RedactionResult<T> Forbidden<T>() => new(RedactionOutcome.Forbidden, default, NoErrors);

    public static RedactionResult<T> Refused<T>(IReadOnlyDictionary<string, string> errors) => new(RedactionOutcome.Refused, default, errors);

    public static RedactionResult<T> Refused<T>(string field, string error) => Refused<T>(new Dictionary<string, string> { [field] = error });
}

/// <summary>
/// A piece of tested text: as it is, or, with a <see cref="Kind"/>, something that would be masked and what found it.
/// <see cref="Detail"/> names the national ID format, or the rule whose pattern found it (<see cref="RuleName"/>); both
/// are null for the pattern being tried.
/// </summary>
public sealed record TestedSegment(string Text, RedactionKind? Kind = null, string? Detail = null, string? RuleName = null);

/// <summary>A detector or pattern that ran out of time on the tested text, and so found nothing in it.</summary>
public sealed record TestedTimeout(RedactionKind Kind, string? Detail, string? RuleName);

/// <summary>
/// PRV-05: what the tester found in a sample: the text in pieces, how many of them would be masked, the text as a step
/// would read once masked (PRV-06), what ran out of time, and whether automatic redaction is off (then nothing is masked).
/// </summary>
public sealed record RedactionTestResult(IReadOnlyList<TestedSegment> Segments, int Matches, string Masked, IReadOnlyList<TestedTimeout> TimedOut, bool RedactionOff);

/// <summary>
/// PRV-03, PRV-05 and PRV-07 (ADR 0042, ADR 0043): a workspace's redaction settings and its own rules, which its Owners
/// and Admins change. Every command checks the actor's role again, so the page's and the API's policy is a second line
/// of defence, and every change is audited. Keeping no original deletes the originals kept so far at once, in the same
/// transaction as the change, and only once the person has confirmed it. The tester shows what would be masked in a
/// sample, with the same code and time limits as new guides.
/// </summary>
public sealed partial class RedactionSettingsService(
    NabuDbContext db,
    RedactionService redaction,
    RedactionReviewService reviews,
    IDomainEvents events,
    TimeProvider time,
    IStringLocalizer l,
    ILogger<RedactionSettingsService> logger)
{
    /// <summary>The longest sample the tester reads: every detector and pattern runs on it, each with its own time limit.</summary>
    public const int MaxSampleLength = 5000;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>The workspace's settings, or null when it does not exist.</summary>
    public async Task<RedactionSettingsView?> GetAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.Id == workspaceId)
            .Select(w => new { w.RedactionSettingsJson, w.OriginalsPolicy, w.RedactionReviewDays })
            .SingleOrDefaultAsync(cancellationToken);
        if (workspace is null)
        {
            return null;
        }

        var kept = await CountOriginalsAsync(workspaceId, cancellationToken);
        var rules = await db.RedactionRules.CountAsync(r => r.WorkspaceId == workspaceId, cancellationToken);
        return new RedactionSettingsView(RedactionSettings.Parse(workspace.RedactionSettingsJson), workspace.OriginalsPolicy, workspace.RedactionReviewDays, kept, redaction.OcrAvailable, rules);
    }

    /// <summary>
    /// PRV-07: how many of the workspace's screenshots keep their original now, those in the trash included: what
    /// <see cref="RedactionReviewService.ApplyOriginalsPolicyAsync"/> deletes when the workspace stops keeping them.
    /// </summary>
    public Task<int> CountOriginalsAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        db.Steps.IgnoreQueryFilters()
            .CountAsync(s => s.OriginalBlobKey != null && db.Guides.IgnoreQueryFilters().Any(g => g.Id == s.GuideId && g.WorkspaceId == workspaceId), cancellationToken);

    /// <summary>The workspace's rules, by kind and then by name.</summary>
    public async Task<IReadOnlyList<RedactionRuleView>> ListRulesAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        await db.RedactionRules.AsNoTracking()
            .Where(r => r.WorkspaceId == workspaceId)
            .OrderBy(r => r.Kind).ThenBy(r => r.Name).ThenBy(r => r.CreatedUtc)
            .Select(r => new RedactionRuleView(r.Id, r.Kind, r.Name, r.Value, r.Enabled, r.CreatedUtc, r.UpdatedUtc))
            .ToListAsync(cancellationToken);

    /// <summary>One of the workspace's rules; null for a rule of another workspace, or none.</summary>
    public Task<RedactionRuleView?> GetRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken cancellationToken) =>
        db.RedactionRules.AsNoTracking()
            .Where(r => r.Id == ruleId && r.WorkspaceId == workspaceId)
            .Select(r => new RedactionRuleView(r.Id, r.Kind, r.Name, r.Value, r.Enabled, r.CreatedUtc, r.UpdatedUtc))
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// PRV-03 and PRV-07: changes the detectors, the originals policy and the review time, audited
    /// (<c>workspace.redaction_settings_changed</c>) when anything changed. The detectors apply to guides recorded from
    /// now on, the review time to reviews that start from now on. Keeping no original deletes the originals kept so far
    /// and starts the review clock of screenshots blurred before reviews ended by themselves; it is refused, with
    /// <c>deleteOriginals</c>, unless <see cref="RedactionSettingsChange.DeleteOriginals"/> confirms it when there are any.
    /// </summary>
    public async Task<RedactionResult<SavedRedactionSettings>> SaveAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, RedactionSettingsChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!WorkspacePermissions.CanManageSettings(role))
        {
            return RedactionResult.Forbidden<SavedRedactionSettings>();
        }

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<string>? formats = null;
        if (change.NationalIdFormats is { } named)
        {
            formats = RedactionChecks.NormalizeFormats(named, out var unknown);
            if (unknown is not null)
            {
                errors["nationalIdFormats"] = l["Nabu does not know the national ID format “{0}”.", unknown];
            }
        }

        if (change.OriginalsPolicy is { } asked && !Enum.IsDefined(asked))
        {
            errors["originalsPolicy"] = l["Choose whether to keep the original screenshots."];
        }

        if (change.ReviewDays is { } reviewDays && !RedactionChecks.IsReviewDays(reviewDays))
        {
            errors["reviewDays"] = l["Enter a number of days from 1 to {0}.", Workspace.MaxRedactionReviewDays];
        }

        if (errors.Count > 0)
        {
            return RedactionResult.Refused<SavedRedactionSettings>(errors);
        }

        var result = await db.InTransactionAsync(
            async ct =>
            {
                // Read under a lock until the transaction ends, so two admins saving at once each see what the other saved.
                var row = await db.Database
                    .SqlQuery<WorkspaceRedactionRow>($"""
                        SELECT [OriginalsPolicy], [RedactionReviewDays], [RedactionSettingsJson]
                        FROM [Workspaces] WITH (UPDLOCK, HOLDLOCK)
                        WHERE [Id] = {workspaceId}
                        """)
                    .SingleOrDefaultAsync(ct);
                if (row is null)
                {
                    return RedactionResult.NotFound<SavedRedactionSettings>();
                }

                var before = RedactionSettings.Parse(row.RedactionSettingsJson);
                var after = before with
                {
                    Enabled = change.Enabled ?? before.Enabled,
                    Emails = change.Emails ?? before.Emails,
                    Phones = change.Phones ?? before.Phones,
                    CardNumbers = change.CardNumbers ?? before.CardNumbers,
                    Ibans = change.Ibans ?? before.Ibans,
                    ApiKeys = change.ApiKeys ?? before.ApiKeys,
                    NationalIdFormats = formats ?? before.NationalIdFormats,
                    StrictMode = change.StrictMode ?? before.StrictMode,
                };
                var detectors = Differences(before, after);
                var previousPolicy = (OriginalsPolicy)row.OriginalsPolicy;
                var policy = change.OriginalsPolicy ?? previousPolicy;
                var days = change.ReviewDays ?? row.RedactionReviewDays;
                if (detectors.Count == 0 && policy == previousPolicy && days == row.RedactionReviewDays)
                {
                    return RedactionResult.Done(new SavedRedactionSettings(Changed: false, OriginalsDeleted: 0));
                }

                if (policy == OriginalsPolicy.KeepNone && previousPolicy != policy && !change.DeleteOriginals)
                {
                    var kept = await CountOriginalsAsync(workspaceId, ct);
                    if (kept > 0)
                    {
                        return RedactionResult.Refused<SavedRedactionSettings>("deleteOriginals", kept == 1
                            ? l["Keeping no original deletes the original kept now, and that cannot be undone. Confirm it to go on."]
                            : l["Keeping no original deletes the {0} originals kept now, and that cannot be undone. Confirm it to go on.", kept.ToString("N0", CultureInfo.CurrentCulture)]);
                    }
                }

                var json = detectors.Count > 0 ? after.ToJson() : row.RedactionSettingsJson;
                await db.Workspaces.Where(w => w.Id == workspaceId).ExecuteUpdateAsync(
                    set => set
                        .SetProperty(w => w.RedactionSettingsJson, json)
                        .SetProperty(w => w.OriginalsPolicy, policy)
                        .SetProperty(w => w.RedactionReviewDays, days),
                    ct);

                // PRV-07: keeping none deletes the originals kept so far, at once, and stages the review of older screenshots.
                var deleted = policy != previousPolicy ? await reviews.ApplyOriginalsPolicyAsync(workspaceId, policy, ct) : 0;
                events.Raise(new RedactionSettingsChanged(previousPolicy.ToString(), policy.ToString(), row.RedactionReviewDays, days, detectors, deleted)
                {
                    WorkspaceId = workspaceId,
                    ActorUserId = actorId,
                });
                return RedactionResult.Done(new SavedRedactionSettings(Changed: true, deleted));
            },
            cancellationToken);

        if (result.Value is { Changed: true } saved)
        {
            LogSaved(workspaceId, actorId, saved.OriginalsDeleted);
        }

        return result;
    }

    /// <summary>PRV-05: adds a rule, on or off, audited (<c>redaction_rule.created</c>); refused once the workspace has the most it can have.</summary>
    public async Task<RedactionResult<RedactionRuleView>> CreateRuleAsync(
        Guid workspaceId, Guid actorId, WorkspaceRole role, string? kind, string? name, string? value, bool enabled, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageSettings(role))
        {
            return RedactionResult.Forbidden<RedactionRuleView>();
        }

        if (!RedactionChecks.TryParseKind(kind, out var parsed))
        {
            return RedactionResult.Refused<RedactionRuleView>("kind", l["Choose what the rule matches: a pattern, a CSS selector, a window or control name, or a blocked or allowed site."]);
        }

        var check = RedactionChecks.CheckRule(parsed, name, value, l);
        if (check.Errors.Count > 0)
        {
            return RedactionResult.Refused<RedactionRuleView>(check.Errors);
        }

        var now = Now;
        var rule = new RedactionRule
        {
            WorkspaceId = workspaceId,
            Kind = parsed,
            Name = check.Name,
            Value = check.Value,
            Enabled = enabled,
            CreatedUtc = now,
            CreatedById = actorId,
            UpdatedUtc = now,
        };
        var added = await db.InTransactionAsync(
            async ct =>
            {
                // The workspace's rules stay locked until the transaction ends, so two requests at once cannot both pass the limit.
                if (await CountRulesLockedAsync(workspaceId, ct) >= RedactionRule.MaxPerWorkspace)
                {
                    return false;
                }

                db.RedactionRules.Add(rule);
                events.Raise(new RedactionRuleCreated(rule.Id, rule.Name, rule.Kind.ToString(), OnOff(rule.Enabled)) { WorkspaceId = workspaceId, ActorUserId = actorId });
                return true;
            },
            cancellationToken);
        if (!added)
        {
            return RedactionResult.Refused<RedactionRuleView>(string.Empty, l["This workspace has {0} rules, the most it can have. Delete one to add another.", RedactionRule.MaxPerWorkspace]);
        }

        LogRule(rule.Id, rule.Kind, workspaceId, "created", actorId);
        return RedactionResult.Done(RedactionRuleView.From(rule));
    }

    /// <summary>
    /// PRV-05: changes a rule's name, value or whether it is on (null leaves each as it is), audited
    /// (<c>redaction_rule.changed</c>) when anything changed. A rule keeps its kind.
    /// </summary>
    public async Task<RedactionResult<RedactionRuleView>> UpdateRuleAsync(
        Guid workspaceId, Guid actorId, WorkspaceRole role, Guid ruleId, string? name, string? value, bool? enabled, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageSettings(role))
        {
            return RedactionResult.Forbidden<RedactionRuleView>();
        }

        var rule = await db.RedactionRules.SingleOrDefaultAsync(r => r.Id == ruleId && r.WorkspaceId == workspaceId, cancellationToken);
        if (rule is null)
        {
            return RedactionResult.NotFound<RedactionRuleView>();
        }

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var newName = rule.Name;
        if (name is not null)
        {
            if (RedactionChecks.CleanName(name) is { } clean)
            {
                newName = clean;
            }
            else
            {
                errors["name"] = RedactionChecks.NameError(l);
            }
        }

        var newValue = rule.Value;
        if (value is not null)
        {
            var (checkedValue, error) = RedactionChecks.CheckValue(rule.Kind, value, l);
            if (error is null)
            {
                newValue = checkedValue!;
            }
            else
            {
                errors["value"] = error;
            }
        }

        if (errors.Count > 0)
        {
            return RedactionResult.Refused<RedactionRuleView>(errors);
        }

        var fields = new List<string>();
        if (!string.Equals(newName, rule.Name, StringComparison.Ordinal))
        {
            fields.Add("name");
        }

        if (!string.Equals(newValue, rule.Value, StringComparison.Ordinal))
        {
            fields.Add("value");
        }

        if (enabled is { } on && on != rule.Enabled)
        {
            fields.Add("enabled");
        }

        if (fields.Count == 0)
        {
            return RedactionResult.Done(RedactionRuleView.From(rule));
        }

        rule.Name = newName;
        rule.Value = newValue;
        rule.Enabled = enabled ?? rule.Enabled;
        rule.UpdatedUtc = Now;
        events.Raise(new RedactionRuleChanged(rule.Id, rule.Name, rule.Kind.ToString(), fields, OnOff(rule.Enabled)) { WorkspaceId = workspaceId, ActorUserId = actorId });
        await db.SaveChangesAsync(cancellationToken);
        LogRule(rule.Id, rule.Kind, workspaceId, "changed", actorId);
        return RedactionResult.Done(RedactionRuleView.From(rule));
    }

    /// <summary>PRV-05: deletes a rule, audited (<c>redaction_rule.deleted</c>). What it found in guides already made stays blurred.</summary>
    public async Task<RedactionResult<bool>> DeleteRuleAsync(Guid workspaceId, Guid actorId, WorkspaceRole role, Guid ruleId, CancellationToken cancellationToken)
    {
        if (!WorkspacePermissions.CanManageSettings(role))
        {
            return RedactionResult.Forbidden<bool>();
        }

        var rule = await db.RedactionRules.AsNoTracking()
            .Where(r => r.Id == ruleId && r.WorkspaceId == workspaceId)
            .Select(r => new { r.Name, r.Kind })
            .SingleOrDefaultAsync(cancellationToken);
        if (rule is null)
        {
            return RedactionResult.NotFound<bool>();
        }

        var deleted = await db.InTransactionAsync(
            async ct =>
            {
                var count = await db.RedactionRules.Where(r => r.Id == ruleId && r.WorkspaceId == workspaceId).ExecuteDeleteAsync(ct);
                if (count == 1)
                {
                    events.Raise(new RedactionRuleDeleted(ruleId, rule.Name, rule.Kind.ToString()) { WorkspaceId = workspaceId, ActorUserId = actorId });
                }

                return count == 1;
            },
            cancellationToken);
        if (!deleted)
        {
            return RedactionResult.NotFound<bool>();
        }

        LogRule(ruleId, rule.Kind, workspaceId, "deleted", actorId);
        return RedactionResult.Done(true);
    }

    /// <summary>
    /// PRV-05: what would be masked in <paramref name="sample"/>: by <paramref name="pattern"/> alone, when there is one
    /// (it must compile), otherwise by the workspace's saved detectors and enabled patterns, as in a new guide. It runs
    /// with the same code and time limits as new guides; a detector or pattern that runs out of time finds nothing, and
    /// the result says so. Nothing is saved.
    /// </summary>
    public async Task<RedactionResult<RedactionTestResult>> TestAsync(Guid workspaceId, string? sample, string? pattern, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(sample))
        {
            errors["sample"] = l["Enter some text to test."];
        }
        else if (sample.Length > MaxSampleLength)
        {
            errors["sample"] = l["Test at most {0} characters at a time.", MaxSampleLength];
        }

        var trying = !string.IsNullOrWhiteSpace(pattern);
        if (trying && RedactionChecks.CheckValue(RedactionRuleKind.Pattern, pattern, l).Error is { } invalid)
        {
            errors["pattern"] = invalid;
        }

        if (errors.Count > 0)
        {
            return RedactionResult.Refused<RedactionTestResult>(errors);
        }

        var text = sample!;
        DetectionOptions options;
        var ruleNames = new Dictionary<string, string>(StringComparer.Ordinal);
        if (trying)
        {
            options = new DetectionOptions
            {
                Emails = false,
                Phones = false,
                CardNumbers = false,
                Ibans = false,
                ApiKeys = false,
                NationalIdFormats = [],
                CustomPatterns = [new CustomPattern(Guid.Empty, pattern!)],
            };
        }
        else if ((await redaction.ForWorkspaceAsync(workspaceId, cancellationToken)).Detection is { } saved)
        {
            options = saved;
            ruleNames = await db.RedactionRules.AsNoTracking()
                .Where(r => r.WorkspaceId == workspaceId && r.Kind == RedactionRuleKind.Pattern)
                .ToDictionaryAsync(r => r.Id.ToString("D"), r => r.Name, StringComparer.Ordinal, cancellationToken);
        }
        else
        {
            return RedactionResult.Done(new RedactionTestResult([new TestedSegment(text)], 0, text, [], RedactionOff: true));
        }

        var timeouts = new List<DetectorTimeout>();
        var matches = SensitiveText.Find(text, options, timeouts);
        var segments = new List<TestedSegment>();
        var position = 0;
        foreach (var match in matches)
        {
            if (match.Start > position)
            {
                segments.Add(new TestedSegment(text[position..match.Start]));
            }

            var (detail, ruleName) = Source(match.Kind, match.Detail, ruleNames);
            segments.Add(new TestedSegment(text.Substring(match.Start, match.Length), match.Kind, detail, ruleName));
            position = match.End;
        }

        if (position < text.Length)
        {
            segments.Add(new TestedSegment(text[position..]));
        }

        var timedOut = new List<TestedTimeout>();
        foreach (var timeout in timeouts)
        {
            var (detail, ruleName) = Source(timeout.Kind, timeout.Detail, ruleNames);
            timedOut.Add(new TestedTimeout(timeout.Kind, detail, ruleName));
        }

        return RedactionResult.Done(new RedactionTestResult(segments, matches.Count, SensitiveText.MaskMatches(text, matches), timedOut, RedactionOff: false));
    }

    /// <summary>The detectors that differ, each with its new state (see <see cref="RedactionSettingsChanged"/>).</summary>
    private static Dictionary<string, string> Differences(RedactionSettings before, RedactionSettings after)
    {
        var changes = new Dictionary<string, string>(StringComparer.Ordinal);
        void Compare(string name, bool was, bool now)
        {
            if (was != now)
            {
                changes[name] = OnOff(now);
            }
        }

        Compare("automaticRedaction", before.Enabled, after.Enabled);
        Compare("emails", before.Emails, after.Emails);
        Compare("phones", before.Phones, after.Phones);
        Compare("cardNumbers", before.CardNumbers, after.CardNumbers);
        Compare("ibans", before.Ibans, after.Ibans);
        Compare("apiKeys", before.ApiKeys, after.ApiKeys);
        Compare("strictMode", before.StrictMode, after.StrictMode);
        if (!before.NationalIdFormats.ToHashSet(StringComparer.Ordinal).SetEquals(after.NationalIdFormats))
        {
            changes["nationalIdFormats"] = after.NationalIdFormats.Count == 0 ? RedactionSettingsChanged.NoFormats : string.Join(' ', after.NationalIdFormats);
        }

        return changes;
    }

    /// <summary>What found a match: the national ID format, or the rule (by ID and name); nothing for the pattern being tried.</summary>
    private static (string? Detail, string? RuleName) Source(RedactionKind kind, string? detail, Dictionary<string, string> ruleNames) =>
        kind != RedactionKind.Custom ? (detail, null)
        : detail is not null && ruleNames.TryGetValue(detail, out var name) ? (detail, name)
        : (null, null);

    private static string OnOff(bool on) => on ? RedactionSettingsChanged.On : RedactionSettingsChanged.Off;

    private Task<int> CountRulesLockedAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM [RedactionRules] WITH (UPDLOCK, HOLDLOCK) WHERE [WorkspaceId] = {workspaceId}")
            .SingleAsync(cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Redaction settings of workspace {WorkspaceId} changed by {UserId}; {OriginalsDeleted} kept originals deleted")]
    private partial void LogSaved(Guid workspaceId, Guid userId, int originalsDeleted);

    [LoggerMessage(Level = LogLevel.Information, Message = "Redaction rule {RuleId} ({Kind}) of workspace {WorkspaceId} {Change} by {UserId}")]
    private partial void LogRule(Guid ruleId, RedactionRuleKind kind, Guid workspaceId, string change, Guid userId);

    private sealed record WorkspaceRedactionRow(int OriginalsPolicy, int RedactionReviewDays, string? RedactionSettingsJson);
}
