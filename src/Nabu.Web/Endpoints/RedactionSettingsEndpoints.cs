using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Nabu.Core.Privacy;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Privacy;
using Nabu.Web.Localization;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// PRV-03, PRV-05 and PRV-07 (ADR 0042, ADR 0043): the redaction settings and rules of the request's workspace (named by
/// the <c>X-Nabu-Workspace</c> header), for its Owners and Admins only, as on the redaction page. Tokens need
/// <c>guides:read</c> to read and test and <c>guides:write</c> to change, as for the other workspace admin endpoints
/// (tags). A rule of another workspace answers 404. Refusals are Problem Details with an error per field.
/// </summary>
internal static class RedactionSettingsEndpoints
{
    /// <summary>The largest request: a sample of 5,000 characters, escaped as JSON, and a pattern.</summary>
    private const long MaxRequestBytes = 64 * 1024;

    public static RouteGroupBuilder MapRedactionSettingsEndpoints(this RouteGroupBuilder api)
    {
        var redaction = api.MapGroup("/workspace/redaction").WithTags("Redaction")
            .RequireAuthorization(Policies.WorkspaceAdmin)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));
        redaction.MapGet("/", GetAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("GetRedactionSettings")
            .WithSummary("The workspace's redaction settings: automatic redaction and each detector, the national ID formats looked for (and those Nabu knows), what is kept of original screenshots and how many are kept now, the review time in days, whether the browser extension must record in strict mode, whether this server reads screenshots (OCR), and how many rules there are.");
        redaction.MapPut("/", SaveAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("SaveRedactionSettings")
            .WithSummary("Changes the redaction settings; a field left out stays as it is. originalsPolicy is KeepForAdmins or KeepNone; strictMode makes everyone who records in the workspace with the browser extension use strict mode. Keeping none deletes the originals kept now, at once and for good, so it needs deleteOriginals: true when there are any; the answer says how many were deleted. Audited.");
        redaction.MapGet("/rules", ListRulesAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("ListRedactionRules")
            .WithSummary("The workspace's own redaction rules, by kind and then by name.");
        redaction.MapGet("/rules/{ruleId:guid}", GetRuleAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("GetRedactionRule")
            .WithSummary("One of the workspace's redaction rules.");
        redaction.MapPost("/rules", CreateRuleAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("CreateRedactionRule")
            .WithSummary("Adds a rule (100 at most): a Pattern (a .NET regular expression, matched without regard to case in screenshots and step text), a CssSelector (blurred by the browser extension in every screenshot, before upload, its text left out of steps), a WindowName or a ControlName (blurred by the desktop recorder in every screenshot, before upload, and left out of steps), a BlockedSite (never recorded by the browser extension) or an AllowedSite (with any, only those are recorded); sites are a host or *. and a host. On unless enabled is false. Audited, without its value.");
        redaction.MapPatch("/rules/{ruleId:guid}", UpdateRuleAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("UpdateRedactionRule")
            .WithSummary("Changes a rule's name, value or whether it is on; a field left out stays as it is. A rule keeps its kind. Audited, without its value.");
        redaction.MapDelete("/rules/{ruleId:guid}", DeleteRuleAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("DeleteRedactionRule")
            .WithSummary("Deletes a rule. What it found in guides already made stays blurred. Audited.");
        redaction.MapPost("/test", TestAsync)
            .RequireApiScope(ApiScopes.WorkspaceAdmin)
            .WithName("TestRedaction")
            .WithSummary("What would be masked in a sample of up to 5,000 characters: by pattern alone when one is given, otherwise by the saved detectors and enabled patterns. The sample comes back in segments, those that would be masked with what found them, with the text as a step would read and whatever ran out of time (and so found nothing). Nothing is saved.");
        return api;
    }

    private static async Task<Results<Ok<RedactionSettingsResponse>, NotFound, ForbidHttpResult>> GetAsync(
        CurrentWorkspace current,
        RedactionSettingsService service,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        return await service.GetAsync(session.WorkspaceId, cancellationToken) is { } view
            ? TypedResults.Ok(RedactionSettingsResponse.From(view, l))
            : TypedResults.NotFound();
    }

    private static async Task<Results<Ok<SavedRedactionSettingsResponse>, NotFound, ValidationProblem, ForbidHttpResult>> SaveAsync(
        SaveRedactionSettingsRequest request,
        CurrentWorkspace current,
        RedactionSettingsService service,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        OriginalsPolicy? policy = null;
        if (request.OriginalsPolicy is not null)
        {
            if (!RedactionChecks.TryParsePolicy(request.OriginalsPolicy, out var parsed))
            {
                return Invalid(new Dictionary<string, string> { ["originalsPolicy"] = l["Choose whether to keep the original screenshots."] });
            }

            policy = parsed;
        }

        var change = new RedactionSettingsChange
        {
            Enabled = request.Enabled,
            Emails = request.Emails,
            Phones = request.Phones,
            CardNumbers = request.CardNumbers,
            Ibans = request.Ibans,
            ApiKeys = request.ApiKeys,
            NationalIdFormats = request.NationalIdFormats,
            StrictMode = request.StrictMode,
            OriginalsPolicy = policy,
            ReviewDays = request.ReviewDays,
            DeleteOriginals = request.DeleteOriginals == true,
        };
        var result = await service.SaveAsync(session.WorkspaceId, session.UserId, session.Role, change, cancellationToken);
        if (result.Outcome != RedactionOutcome.Done)
        {
            return result.Outcome switch
            {
                RedactionOutcome.NotFound => TypedResults.NotFound(),
                RedactionOutcome.Forbidden => TypedResults.Forbid(),
                _ => Invalid(result.Errors),
            };
        }

        var view = await service.GetAsync(session.WorkspaceId, cancellationToken);
        return view is null
            ? TypedResults.NotFound()
            : TypedResults.Ok(new SavedRedactionSettingsResponse(RedactionSettingsResponse.From(view, l), result.Value!.OriginalsDeleted));
    }

    private static async Task<Results<Ok<IReadOnlyList<RedactionRuleResponse>>, ForbidHttpResult>> ListRulesAsync(
        CurrentWorkspace current,
        RedactionSettingsService service,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var rules = await service.ListRulesAsync(session.WorkspaceId, cancellationToken);
        return TypedResults.Ok<IReadOnlyList<RedactionRuleResponse>>([.. rules.Select(RedactionRuleResponse.From)]);
    }

    private static async Task<Results<Ok<RedactionRuleResponse>, NotFound, ForbidHttpResult>> GetRuleAsync(
        Guid ruleId,
        CurrentWorkspace current,
        RedactionSettingsService service,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        return await service.GetRuleAsync(session.WorkspaceId, ruleId, cancellationToken) is { } rule
            ? TypedResults.Ok(RedactionRuleResponse.From(rule))
            : TypedResults.NotFound();
    }

    private static async Task<Results<Created<RedactionRuleResponse>, ValidationProblem, ForbidHttpResult>> CreateRuleAsync(
        CreateRedactionRuleRequest request,
        CurrentWorkspace current,
        RedactionSettingsService service,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var result = await service.CreateRuleAsync(session.WorkspaceId, session.UserId, session.Role, request.Kind, request.Name, request.Value, request.Enabled ?? true, cancellationToken);
        return result.Outcome switch
        {
            RedactionOutcome.Done => TypedResults.Created($"/api/v1/workspace/redaction/rules/{result.Value!.Id}", RedactionRuleResponse.From(result.Value)),
            RedactionOutcome.Forbidden => TypedResults.Forbid(),
            _ => Invalid(result.Errors),
        };
    }

    private static async Task<Results<Ok<RedactionRuleResponse>, NotFound, ValidationProblem, ForbidHttpResult>> UpdateRuleAsync(
        Guid ruleId,
        UpdateRedactionRuleRequest request,
        CurrentWorkspace current,
        RedactionSettingsService service,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var result = await service.UpdateRuleAsync(session.WorkspaceId, session.UserId, session.Role, ruleId, request.Name, request.Value, request.Enabled, cancellationToken);
        return result.Outcome switch
        {
            RedactionOutcome.Done => TypedResults.Ok(RedactionRuleResponse.From(result.Value!)),
            RedactionOutcome.NotFound => TypedResults.NotFound(),
            RedactionOutcome.Forbidden => TypedResults.Forbid(),
            _ => Invalid(result.Errors),
        };
    }

    private static async Task<Results<NoContent, NotFound, ForbidHttpResult>> DeleteRuleAsync(
        Guid ruleId,
        CurrentWorkspace current,
        RedactionSettingsService service,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var result = await service.DeleteRuleAsync(session.WorkspaceId, session.UserId, session.Role, ruleId, cancellationToken);
        return result.Outcome switch
        {
            RedactionOutcome.Done => TypedResults.NoContent(),
            RedactionOutcome.Forbidden => TypedResults.Forbid(),
            _ => TypedResults.NotFound(),
        };
    }

    private static async Task<Results<Ok<RedactionTestResponse>, ValidationProblem, ForbidHttpResult>> TestAsync(
        TestRedactionRequest request,
        CurrentWorkspace current,
        RedactionSettingsService service,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return TypedResults.Forbid();
        }

        var result = await service.TestAsync(session.WorkspaceId, request.Sample, request.Pattern, cancellationToken);
        return result.Succeeded ? TypedResults.Ok(RedactionTestResponse.From(result.Value!, l)) : Invalid(result.Errors);
    }

    /// <summary>Problem Details with each refused field (an empty name is the request as a whole), titled by the first reason.</summary>
    private static ValidationProblem Invalid(IReadOnlyDictionary<string, string> errors) =>
        TypedResults.ValidationProblem(errors.ToDictionary(e => e.Key, e => new[] { e.Value }), title: errors.Values.FirstOrDefault());
}

/// <summary>PRV-03 and PRV-07: the workspace's redaction settings.</summary>
/// <param name="Enabled">Automatic redaction as a whole; off, nothing is found in screenshots or masked in step text.</param>
/// <param name="OriginalsKept">How many screenshots keep their original now: what keeping none would delete.</param>
/// <param name="OcrAvailable">Whether this server reads screenshots; without it only step text is masked.</param>
internal sealed record RedactionSettingsResponse(
    bool Enabled,
    bool Emails,
    bool Phones,
    bool CardNumbers,
    bool Ibans,
    bool ApiKeys,
    IReadOnlyList<string> NationalIdFormats,
    OriginalsPolicy OriginalsPolicy,
    int ReviewDays,
    int MaxReviewDays,
    int OriginalsKept,
    bool OcrAvailable,
    int Rules,
    int MaxRules,
    IReadOnlyList<NationalIdFormatResponse> KnownNationalIdFormats)
{
    public static RedactionSettingsResponse From(RedactionSettingsView view, IStringLocalizer l) => new(
        view.Detection.Enabled,
        view.Detection.Emails,
        view.Detection.Phones,
        view.Detection.CardNumbers,
        view.Detection.Ibans,
        view.Detection.ApiKeys,
        view.Detection.NationalIdFormats,
        view.OriginalsPolicy,
        view.ReviewDays,
        Core.Workspaces.Workspace.MaxRedactionReviewDays,
        view.OriginalsKept,
        view.OcrAvailable,
        view.Rules,
        RedactionRule.MaxPerWorkspace,
        [.. NationalIds.Formats.Select(f => new NationalIdFormatResponse(f.Name, l.NationalIdFormat(f), f.OnByDefault))])
    {
        StrictMode = view.Detection.StrictMode,
    };

    /// <summary>PRV-04 (ADR 0047): everyone who records in the workspace with the browser extension uses strict mode.</summary>
    public bool StrictMode { get; init; }
}

/// <summary>A national ID format Nabu knows, described in the request's language.</summary>
internal sealed record NationalIdFormatResponse(string Name, string Description, bool OnByDefault);

/// <summary>The settings as saved, and how many kept originals were deleted (when the workspace stopped keeping them).</summary>
internal sealed record SavedRedactionSettingsResponse(RedactionSettingsResponse Settings, int OriginalsDeleted);

/// <summary>What to change; whatever is left out (null) stays as it is.</summary>
internal sealed record SaveRedactionSettingsRequest(
    bool? Enabled,
    bool? Emails,
    bool? Phones,
    bool? CardNumbers,
    bool? Ibans,
    bool? ApiKeys,
    IReadOnlyList<string>? NationalIdFormats,
    string? OriginalsPolicy,
    int? ReviewDays,
    bool? DeleteOriginals,
    bool? StrictMode = null);

internal sealed record RedactionRuleResponse(Guid Id, RedactionRuleKind Kind, string Name, string Value, bool Enabled, DateTime CreatedUtc, DateTime UpdatedUtc)
{
    public static RedactionRuleResponse From(RedactionRuleView rule) => new(rule.Id, rule.Kind, rule.Name, rule.Value, rule.Enabled, rule.CreatedUtc, rule.UpdatedUtc);
}

/// <summary>A new rule: its kind (Pattern, CssSelector, WindowName, BlockedSite, AllowedSite or ControlName), name and value; on unless enabled is false.</summary>
internal sealed record CreateRedactionRuleRequest(string? Kind, string? Name, string? Value, bool? Enabled);

/// <summary>What to change in a rule; whatever is left out (null) stays as it is.</summary>
internal sealed record UpdateRedactionRuleRequest(string? Name, string? Value, bool? Enabled);

/// <summary>A sample, and optionally a pattern to try on its own.</summary>
internal sealed record TestRedactionRequest(string? Sample, string? Pattern);

/// <summary>PRV-05: what would be masked in the sample (see <see cref="RedactionTestResult"/>).</summary>
internal sealed record RedactionTestResponse(IReadOnlyList<TestSegmentResponse> Segments, int Matches, string Masked, IReadOnlyList<TestTimeoutResponse> TimedOut, bool RedactionOff)
{
    public static RedactionTestResponse From(RedactionTestResult result, IStringLocalizer l) => new(
        [.. result.Segments.Select(s => new TestSegmentResponse(s.Text, s.Kind, s.Detail, s.Kind is { } kind ? l.Found(kind, s.Detail, s.RuleName) : null))],
        result.Matches,
        result.Masked,
        [.. result.TimedOut.Select(t => new TestTimeoutResponse(t.Kind, t.Detail, l.Found(t.Kind, t.Detail, t.RuleName)))],
        result.RedactionOff);
}

/// <summary>A piece of the sample; with a kind, it would be masked, and the label says what found it.</summary>
internal sealed record TestSegmentResponse(string Text, RedactionKind? Kind, string? Detail, string? Label);

/// <summary>A detector or pattern that ran out of time on the sample, and so found nothing in it.</summary>
internal sealed record TestTimeoutResponse(RedactionKind Kind, string? Detail, string Label);
