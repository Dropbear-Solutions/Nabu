using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Guides;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// EDT-01 to EDT-03, EDT-05, IMG-01 to IMG-03 and PRV-02: the editor's autosave API for steps. Every route needs Edit
/// permission on the guide (SEC-15: 404 for a guide the caller cannot see, 403 for a viewer) and only reaches steps of
/// that guide. Every successful change answers with the guide's new row version and the order of all steps with their
/// row versions, so the editor never sends a stale one. GEN-06: section headings are rows too; they are renamed with
/// PATCH and removed with DELETE, like steps.
/// </summary>
internal static class StepEndpoints
{
    public const string ImagePart = "image";
    public const string RowVersionPart = "rowVersion";

    public static RouteGroupBuilder MapStepEndpoints(this RouteGroupBuilder api)
    {
        var steps = api.MapGroup("/guides/{guideId:guid}/steps").WithTags("Steps").RequireAuthorization(Policies.GuideEdit).RequireApiScope(ApiScopes.GuidesWrite);
        steps.MapPost("/", AddAsync)
            .WithName("AddStep")
            .WithSummary("Adds a manual step after afterStepId (first when null), with optional rich-text instructionHtml (EDT-03).");
        steps.MapPut("/order", ReorderAsync)
            .WithName("ReorderSteps")
            .WithSummary("Puts the steps in the order of stepIds, which must list every step once; 409 if steps were added or deleted meanwhile (EDT-02).");
        steps.MapPatch("/{stepId:guid}", UpdateAsync)
            .WithName("UpdateStep")
            .WithSummary("Changes the instruction (sanitised rich text) or the image layers (highlight, crop, blur) of a step, or renames a section heading (instructionHtml: its title as plain text). Send the step's rowVersion; 409 means someone else saved first.");
        steps.MapDelete("/{stepId:guid}", DeleteAsync)
            .WithName("DeleteStep")
            .WithSummary("Deletes a step, or removes a section heading and leaves its steps (query rowVersion required). It can be restored for an hour (EDT-02).");
        steps.MapPost("/{stepId:guid}/restore", RestoreAsync)
            .WithName("RestoreStep")
            .WithSummary("Undoes the delete of a step: it goes back where it was.");
        steps.MapPost("/{stepId:guid}/duplicate", DuplicateAsync)
            .WithName("DuplicateStep")
            .WithSummary("Copies a step, image and layers included, right after it (EDT-02).");
        steps.MapPost("/{stepId:guid}/merge", MergeAsync)
            .WithName("MergeSteps")
            .WithSummary("Merges a step with the step after it into one step with both texts (EDT-09). When both have a screenshot, keepImage says whose to keep: This (the default) or Next. The step whose screenshot is kept stays (this step, when only one or neither has one) and the other is deleted, and can be restored for an hour. Send both rowVersions.");
        steps.MapDelete("/{stepId:guid}/image", RemoveImageAsync)
            .WithName("RemoveStepImage")
            .WithSummary("Takes the screenshot off a step; its text stays (EDT-10). Query rowVersion required. The answer's imageUndo brings it back for an hour.");
        steps.MapPost("/{stepId:guid}/image/restore", RestoreImageAsync)
            .WithName("RestoreStepImage")
            .WithSummary("Undoes replacing or removing a step's screenshot (EDT-06): send the imageUndo token the change answered with, less than an hour old, and the step's rowVersion. The answer's imageUndo brings back the screenshot this replaced, for a redo.");
        steps.MapPost("/import", InsertFromGuideAsync)
            .WithName("InsertStepsFromGuide")
            .WithSummary("Copies steps, headings and callouts of another guide you can read, in the same workspace, after afterStepId (first when null); all of them unless stepIds lists some. What was blurred is drawn into the copied screenshots (EDT-11).");
        steps.MapPost("/{stepId:guid}/image", SetImageAsync)
            .RequireRateLimiting(RateLimits.Upload)
            .WithMetadata(new RequestSizeLimitAttribute(RecordingEndpoints.MaxStepRequestBytes))
            .Accepts<IFormFile>("multipart/form-data")
            .WithName("SetStepImage")
            .WithSummary("Replaces a step's image (form part 'image': PNG, JPEG or WebP; form field 'rowVersion'). Its layers are reset (EDT-03). When the step had an image, the answer's imageUndo brings it back for an hour.");
        return api;
    }

    private static async Task<Results<Created<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> AddAsync(
        AddStepRequest request,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var result = await steps.InsertAsync(access, new NewStep(request.AfterStepId, request.InstructionHtml, request.Kind ?? StepKind.Step, request.CalloutStyle), cancellationToken);
        return Created(result, access, media, l);
    }

    private static async Task<Results<Created<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> DuplicateAsync(
        Guid stepId,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        var result = await steps.DuplicateAsync(access, stepId, cancellationToken);
        return Created(result, access, media, l);
    }

    private static async Task<Results<Ok<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> UpdateAsync(
        Guid stepId,
        UpdateStepRequest request,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!GuideEndpoints.TryDecodeRowVersion(request.RowVersion, out var rowVersion))
        {
            return Invalid(l["Send the rowVersion of the step you are changing."], "rowVersion");
        }

        StepView? view = null;
        if (request.View is { ValueKind: not JsonValueKind.Null } json)
        {
            var raw = json.GetRawText();
            if (raw.Length > Step.ViewJsonMaxLength)
            {
                return Invalid(l["The image layers are too large to save. Remove some annotations or drawings."], "view");
            }

            if (json.ValueKind != JsonValueKind.Object || !StepView.TryParse(raw, out var parsed))
            {
                return Invalid(l["The image layers are not valid (at most {0} blurred regions and {1} annotations).", StepView.MaxBlurs, StepView.MaxAnnotations], "view");
            }

            view = parsed;
        }

        var access = context.GetGuideAccess();
        var result = await steps.UpdateAsync(access, stepId, new StepChanges(request.InstructionHtml, view, request.CalloutStyle), rowVersion, cancellationToken);
        return Ok(result, access, media, l);
    }

    private static async Task<Results<Ok<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> DeleteAsync(
        Guid stepId,
        [FromQuery(Name = "rowVersion")] string? rowVersionText,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!GuideEndpoints.TryDecodeRowVersion(rowVersionText, out var rowVersion))
        {
            return Invalid(l["Send the rowVersion of the step you are deleting."], "rowVersion");
        }

        var access = context.GetGuideAccess();
        var result = await steps.DeleteAsync(access, stepId, rowVersion, cancellationToken);
        return Ok(result with { Step = null }, access, media, l);
    }

    private static async Task<Results<Ok<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> RestoreAsync(
        Guid stepId,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        var access = context.GetGuideAccess();
        return Ok(await steps.RestoreAsync(access, stepId, cancellationToken), access, media, l);
    }

    private static async Task<Results<Ok<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> ReorderAsync(
        ReorderStepsRequest request,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (request.StepIds is null)
        {
            return Invalid(l["Send stepIds: every step of the guide, in the new order."], "stepIds");
        }

        var access = context.GetGuideAccess();
        return Ok(await steps.ReorderAsync(access, request.StepIds, cancellationToken), access, media, l);
    }

    private static async Task<Results<Ok<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> SetImageAsync(
        Guid stepId,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasFormContentType)
        {
            return Invalid(l["Send the image as multipart/form-data."], ImagePart);
        }

        var form = await context.Request.ReadFormAsync(cancellationToken);
        if (!GuideEndpoints.TryDecodeRowVersion(form[RowVersionPart].ToString(), out var rowVersion))
        {
            return Invalid(l["Send the rowVersion of the step you are changing."], RowVersionPart);
        }

        if (form.Files.GetFile(ImagePart) is not { Length: > 0 } file)
        {
            return Invalid(l["Choose an image."], ImagePart);
        }

        var access = context.GetGuideAccess();
        await using var image = file.OpenReadStream();
        return Ok(await steps.SetImageAsync(access, stepId, image, rowVersion, cancellationToken), access, media, l);
    }

    private static async Task<Results<Ok<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> MergeAsync(
        Guid stepId,
        MergeStepsRequest request,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!GuideEndpoints.TryDecodeRowVersion(request.RowVersion, out var rowVersion) || !GuideEndpoints.TryDecodeRowVersion(request.NextRowVersion, out var nextRowVersion))
        {
            return Invalid(l["Send the rowVersion of both steps you are merging."], "rowVersion");
        }

        var access = context.GetGuideAccess();
        return Ok(await steps.MergeAsync(access, stepId, rowVersion, nextRowVersion, request.KeepImage ?? MergeImage.This, cancellationToken), access, media, l);
    }

    private static async Task<Results<Ok<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> RemoveImageAsync(
        Guid stepId,
        [FromQuery(Name = "rowVersion")] string? rowVersionText,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!GuideEndpoints.TryDecodeRowVersion(rowVersionText, out var rowVersion))
        {
            return Invalid(l["Send the rowVersion of the step you are changing."], "rowVersion");
        }

        var access = context.GetGuideAccess();
        return Ok(await steps.RemoveImageAsync(access, stepId, rowVersion, cancellationToken), access, media, l);
    }

    private static async Task<Results<Ok<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> RestoreImageAsync(
        Guid stepId,
        RestoreStepImageRequest request,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!GuideEndpoints.TryDecodeRowVersion(request.RowVersion, out var rowVersion))
        {
            return Invalid(l["Send the rowVersion of the step you are changing."], "rowVersion");
        }

        var access = context.GetGuideAccess();
        return Ok(await steps.RestoreImageAsync(access, stepId, request.Token, rowVersion, cancellationToken), access, media, l);
    }

    private static async Task<Results<Created<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>>> InsertFromGuideAsync(
        InsertStepsRequest request,
        HttpContext context,
        StepService steps,
        GuideMediaService media,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (request.SourceGuideId is not { } source)
        {
            return Invalid(l["Choose the guide to insert steps from."], "sourceGuideId");
        }

        var access = context.GetGuideAccess();
        return Created(await steps.InsertFromGuideAsync(access, source, request.StepIds, request.AfterStepId, cancellationToken), access, media, l);
    }

    private static Results<Created<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>> Created(StepResult result, GuideAccess access, GuideMediaService media, IStringLocalizer l) =>
        result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Created($"/api/v1/guides/{access.Guide.Id}", ToResponse(result, access, media)),
            StepOutcome.NotFound => TypedResults.NotFound(),
            StepOutcome.Conflict => TypedResults.Conflict(Conflict(result.Error!, l)),
            _ => Invalid(result.Error!),
        };

    private static Results<Ok<StepChangeResponse>, ValidationProblem, NotFound, Conflict<ProblemDetails>> Ok(StepResult result, GuideAccess access, GuideMediaService media, IStringLocalizer l) =>
        result.Outcome switch
        {
            StepOutcome.Saved => TypedResults.Ok(ToResponse(result, access, media)),
            StepOutcome.NotFound => TypedResults.NotFound(),
            StepOutcome.Conflict => TypedResults.Conflict(Conflict(result.Error!, l)),
            _ => Invalid(result.Error!),
        };

    private static StepChangeResponse ToResponse(StepResult result, GuideAccess access, GuideMediaService media)
    {
        var order = result.Order ?? [];
        StepResponse? step = null;
        if (result.Step is { } saved)
        {
            var number = order.FirstOrDefault(p => p.Id == saved.Id)?.Number;
            step = GuideEndpoints.ToStepResponse(saved, number, access.CanEdit ? GuideImageEndpoints.EditableImage(access.Guide.Id, saved) : null, access.CanEdit);
        }

        StepResponse Response(Step row) => GuideEndpoints.ToStepResponse(
            row,
            order.FirstOrDefault(p => p.Id == row.Id)?.Number,
            access.CanEdit ? GuideImageEndpoints.EditableImage(access.Guide.Id, row) : null,
            access.CanEdit);

        return new StepChangeResponse(
            step,
            Convert.ToBase64String(result.GuideRowVersion!),
            [.. order.Select(p => new StepPositionResponse(p.Id, p.Number, Convert.ToBase64String(p.RowVersion)))],
            result.Added is { } added ? [.. added.Select(Response)] : null,
            result.ImageUndo);
    }

    private static ProblemDetails Conflict(string detail, IStringLocalizer l) => new()
    {
        Status = StatusCodes.Status409Conflict,
        Title = l["Someone else changed this in the meantime."],
        Detail = detail,
    };

    private static ValidationProblem Invalid(string error, string field = "") =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] }, title: error);
}

/// <summary>EDT-03, EDT-07 and EDT-08: <c>kind</c> is <c>Step</c> (the default), <c>Section</c> or <c>Callout</c>.</summary>
internal sealed record AddStepRequest(Guid? AfterStepId, string? InstructionHtml, StepKind? Kind = null, CalloutStyle? CalloutStyle = null);

internal sealed record UpdateStepRequest(string? RowVersion, string? InstructionHtml, JsonElement? View, CalloutStyle? CalloutStyle = null);

/// <summary>EDT-09: the row versions of the step and of the step after it, and whose screenshot to keep when both have one.</summary>
internal sealed record MergeStepsRequest(string? RowVersion, string? NextRowVersion, MergeImage? KeepImage = null);

/// <summary>EDT-11: the guide to copy from, which of its rows (all when null), and where to put them.</summary>
internal sealed record InsertStepsRequest(Guid? SourceGuideId, IReadOnlyList<Guid>? StepIds, Guid? AfterStepId);

internal sealed record ReorderStepsRequest(IReadOnlyList<Guid>? StepIds);

/// <summary>EDT-06 (ADR 0056): the imageUndo token a change of the step's screenshot answered with, and the step's row version.</summary>
internal sealed record RestoreStepImageRequest(string? Token, string? RowVersion);

/// <summary>A row's place in the guide: its number (null for a section heading, GEN-06) and row version.</summary>
internal sealed record StepPositionResponse(Guid Id, int? Number, string RowVersion);

/// <summary>The step that changed (absent after a delete), the guide's new row version, and every step in order.</summary>
/// <summary>
/// <see cref="Added"/>: EDT-11, the rows an insert from another guide made. <see cref="ImageUndo"/>: EDT-06 (ADR 0056),
/// after a screenshot was replaced or removed, an opaque token that brings back the one the step had, through
/// <c>POST .../image/restore</c>, for an hour. Both are left out of other answers.
/// </summary>
internal sealed record StepChangeResponse(
    StepResponse? Step,
    string GuideRowVersion,
    IReadOnlyList<StepPositionResponse> Steps,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<StepResponse>? Added = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ImageUndo = null);
