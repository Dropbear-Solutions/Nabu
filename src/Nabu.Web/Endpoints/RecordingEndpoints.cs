using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Core.Privacy;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Privacy;
using Nabu.Infrastructure.Recordings;
using Nabu.Web.Localization;
using Nabu.Web.Recordings;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Endpoints;

/// <summary>
/// CAP-08: the extension uploads a recording here. <c>POST /recordings</c> starts one in the current workspace
/// (header <c>X-Nabu-Workspace</c>), each event is posted to <c>/recordings/{id}/steps</c> as
/// <c>multipart/form-data</c> (part <c>event</c>: the event JSON; part <c>image</c>: its PNG screenshot, optional),
/// and <c>/recordings/{id}/complete</c> queues guide generation (GEN-01). The extension then polls
/// <c>GET /recordings/{id}</c> until the guide is ready and opens <c>editorUrl</c>.
/// <para>
/// Recording API v1.1 (ADR 0045, <c>apiMinorVersion</c> 1 in <c>/server-info</c>) adds, next to these unchanged v0.1
/// calls: a start body with the recording's source and the client's id for it; <c>PUT /recordings/{id}/steps/{stepId}</c>,
/// idempotent per the id the client gave the step when it captured it, with its order sent explicitly; screenshots in
/// resumable chunks (<c>PUT …/steps/{stepId}/image</c> with <c>Content-Range</c>); and completion by the list of step
/// ids.
/// </para>
/// </summary>
internal static class RecordingEndpoints
{
    public const string EventPart = "event";
    public const string ImagePart = "image";

    /// <summary>v1.1: the form field that announces a screenshot sent in chunks, with its size in bytes.</summary>
    public const string ImageBytesPart = "imageBytes";

    /// <summary>The largest step upload: a screenshot of at most 25 MB plus the event.</summary>
    public const long MaxStepRequestBytes = RecordingService.MaxImageBytes + (1024 * 1024);

    /// <summary>The largest chunk of a screenshot, plus room for the request's own overhead.</summary>
    public const long MaxChunkRequestBytes = RecordingService.MaxChunkBytes + (64 * 1024);

    private const int MaxEventPartBytes = 64 * 1024;

    public static RouteGroupBuilder MapRecordingEndpoints(this RouteGroupBuilder api)
    {
        var recordings = api.MapGroup("/recordings").WithTags("Recordings").RequireRateLimiting(RateLimits.Recording).RequireApiScope(ApiScopes.RecordingsWrite);
        recordings.MapPost("/", StartAsync)
            .RequireAuthorization(Policies.WorkspaceEditor)
            .Accepts<StartRecordingBody>(isOptional: true, "application/json")
            .WithName("StartRecording")
            .WithSummary("Starts uploading a recording to the current workspace. Editors and above only. v1.1: send the source and your id for the recording; starting again with the same id returns it (200).");
        recordings.MapPost("/{recordingId:guid}/steps", UploadStepAsync)
            .RequireAuthorization(Policies.RecordingOwner)
            .WithMetadata(new RequestSizeLimitAttribute(MaxStepRequestBytes))
            .Accepts<IFormFile>("multipart/form-data")
            .WithName("UploadRecordingStep")
            .WithSummary("v0.1: uploads one event (form part 'event', JSON) and its screenshot (form part 'image', PNG, optional). Re-sending a sequence number replaces it.");
        recordings.MapPut("/{recordingId:guid}/steps/{stepId:guid}", PutStepAsync)
            .RequireAuthorization(Policies.RecordingOwner)
            .WithMetadata(new RequestSizeLimitAttribute(MaxStepRequestBytes))
            .Accepts<IFormFile>("multipart/form-data")
            .WithName("PutRecordingStep")
            .WithSummary("v1.1: uploads the step with this client id (form part 'event', format version 2 with its order), with its screenshot ('image') or the size of one sent in chunks ('imageBytes'). Idempotent.");
        recordings.MapPut("/{recordingId:guid}/steps/{stepId:guid}/image", PutImageChunkAsync)
            .RequireAuthorization(Policies.RecordingOwner)
            .WithMetadata(new RequestSizeLimitAttribute(MaxChunkRequestBytes))
            .Accepts<byte[]>("application/octet-stream")
            .WithName("PutRecordingStepImageChunk")
            .WithSummary("v1.1: uploads part of a step's screenshot (Content-Range: bytes start-end/total, at most 4 MB). Answers how many bytes have arrived; resume from there.");
        recordings.MapPost("/{recordingId:guid}/complete", CompleteAsync)
            .RequireAuthorization(Policies.RecordingOwner)
            .Accepts<CompleteRecordingRequest>(isOptional: true, "application/json")
            .WithName("CompleteRecording")
            .WithSummary("Ends the upload and starts generating the guide. Send eventCount (v0.1) or stepIds (v1.1) to have missing uploads reported (409).");
        recordings.MapGet("/{recordingId:guid}", GetAsync)
            .RequireAuthorization(Policies.RecordingOwner)
            .WithName("GetRecording")
            .WithSummary("Returns the recording's state and, once generated, the guide's address and editor address.");
        recordings.MapGet("/policy", GetPolicyAsync)
            .RequireAuthorization(Policies.WorkspaceEditor)
            .WithName("GetRecordingPolicy")
            .WithSummary("What the current workspace asks of recorders (ADR 0047): whether strict mode is required, the detectors and the workspace's own patterns that strict mode uses, the CSS selectors whose elements are always blurred, the window and control names the desktop recorder blurs (ADR 0068), and the blocked and allowed sites. Editors and above only. Only enabled rules are listed.");
        return api;
    }

    /// <summary>
    /// PRV-04, PRV-05 and CAP-16 (ADR 0047): the current workspace's recording policy. The browser extension reads it
    /// before it records, keeps it for when the server cannot be reached, and applies it with its own settings and
    /// those its organisation manages (ADM-08), each of which can only make recording stricter.
    /// </summary>
    private static async Task<Results<Ok<RecordingPolicyResponse>, NotFound, ForbidHttpResult>> GetPolicyAsync(
        HttpContext context,
        CurrentWorkspace current,
        RedactionService redaction,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        if (await redaction.RecordingPolicyAsync(session.WorkspaceId, cancellationToken) is not { } policy)
        {
            return TypedResults.NotFound();
        }

        // Rules change rarely, but a recorder must not keep a policy from before a change for long.
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(RecordingPolicyResponse.From(policy));
    }

    private static async Task<Results<Created<RecordingResponse>, Ok<RecordingResponse>, ValidationProblem, ForbidHttpResult, Conflict<ProblemDetails>>> StartAsync(
        HttpContext context,
        CurrentWorkspace current,
        RecordingService recordings,
        IPublicUrls urls,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { } session)
        {
            return TypedResults.Forbid();
        }

        // v0.1 extensions send no body; v1.1 clients say what is recording and give the recording their own id.
        var (body, invalid) = await ReadOptionalJsonAsync<StartRecordingBody>(context, "source", l, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        RecordingSource source;
        switch (body?.Source?.Trim().ToLowerInvariant())
        {
            case null or "browser":
                source = RecordingSource.Browser;
                break;
            case "desktop":
                source = RecordingSource.Desktop;
                break;
            default:
                return Invalid(l["The source must be browser or desktop."], "source");
        }

        var result = await recordings.StartAsync(session.WorkspaceId, session.UserId, session.Role, new StartRecordingRequest(source, body?.ClientId), cancellationToken);
        if (result.Recording is not { } recording)
        {
            return result.Conflict ? Closed(l, result.Error!) : Invalid(result.Error!, source == RecordingSource.Browser ? string.Empty : "source");
        }

        var response = RecordingResponse.From(recording, urls, l);
        return result.Created ? TypedResults.Created($"/api/v1/recordings/{response.Id}", response) : TypedResults.Ok(response);
    }

    private static async Task<Results<NoContent, ValidationProblem, Conflict<ProblemDetails>>> UploadStepAsync(
        HttpContext context,
        RecordingService recordings,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasFormContentType)
        {
            return Invalid(l["Send the step as multipart/form-data."], EventPart);
        }

        var form = await context.Request.ReadFormAsync(cancellationToken);
        var eventJson = await ReadEventPartAsync(form, cancellationToken);
        if (eventJson is null)
        {
            return Invalid(l["The form part 'event' with the event JSON is missing or too large."], EventPart);
        }

        var file = form.Files.GetFile(ImagePart);
        await using var image = file?.OpenReadStream();
        var result = await recordings.AddEventAsync(context.GetRecording(), eventJson, image, cancellationToken);
        return result.Outcome switch
        {
            UploadOutcome.Stored => TypedResults.NoContent(),
            UploadOutcome.Closed or UploadOutcome.Conflict => Closed(l, result.Error!),
            _ => Invalid(result.Error!, result.ImageError ? ImagePart : EventPart),
        };
    }

    private static async Task<Results<Ok<UploadedStep>, ValidationProblem, Conflict<ProblemDetails>>> PutStepAsync(
        HttpContext context,
        Guid stepId,
        RecordingService recordings,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasFormContentType)
        {
            return Invalid(l["Send the step as multipart/form-data."], EventPart);
        }

        var form = await context.Request.ReadFormAsync(cancellationToken);
        var eventJson = await ReadEventPartAsync(form, cancellationToken);
        if (eventJson is null)
        {
            return Invalid(l["The form part 'event' with the event JSON is missing or too large."], EventPart);
        }

        long? imageBytes = null;
        if (form.TryGetValue(ImageBytesPart, out var announced))
        {
            if (announced.Count != 1 || !long.TryParse(announced[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size))
            {
                return Invalid(l["Send the size of the screenshot in bytes."], ImageBytesPart);
            }

            imageBytes = size;
        }

        var file = form.Files.GetFile(ImagePart);
        await using var image = file?.OpenReadStream();
        var result = await recordings.PutStepAsync(context.GetRecording(), stepId, eventJson, image, imageBytes, cancellationToken);
        return result.Outcome switch
        {
            UploadOutcome.Stored => TypedResults.Ok(result.Step!),
            UploadOutcome.Closed or UploadOutcome.Conflict => Closed(l, result.Error!),
            _ => Invalid(result.Error!, result.ImageError ? ImagePart : EventPart),
        };
    }

    private static async Task<Results<Ok<ImageChunkResponse>, ValidationProblem, Conflict<ProblemDetails>>> PutImageChunkAsync(
        HttpContext context,
        Guid stepId,
        RecordingService recordings,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        if (!ContentRangeHeaderValue.TryParse(context.Request.Headers.ContentRange.ToString(), out var range)
            || range is not { Unit: "bytes", From: { } from, To: { } to, Length: { } total })
        {
            return Invalid(l["Send a Content-Range of the form bytes start-end/total."], "Content-Range");
        }

        var result = await recordings.AppendImageChunkAsync(context.GetRecording(), stepId, from, to, total, context.Request.Body, cancellationToken);
        var progress = new Dictionary<string, object?> { ["receivedBytes"] = result.ReceivedBytes, ["totalBytes"] = result.TotalBytes };
        return result.Outcome switch
        {
            ChunkOutcome.Accepted => TypedResults.Ok(new ImageChunkResponse(result.ReceivedBytes, result.TotalBytes ?? total, result.Complete)),
            ChunkOutcome.OutOfOrder => Closed(l, result.Error!, l["This part of the screenshot is not the next one."], progress),
            ChunkOutcome.UnknownStep or ChunkOutcome.Closed => Closed(l, result.Error!),
            ChunkOutcome.InvalidImage => Invalid(result.Error!, ImagePart),
            _ => Invalid(result.Error!, "Content-Range"),
        };
    }

    private static async Task<Results<Accepted<RecordingResponse>, ValidationProblem, Conflict<ProblemDetails>>> CompleteAsync(
        HttpContext context,
        RecordingService recordings,
        IPublicUrls urls,
        IStringLocalizer<SharedResource> l,
        CancellationToken cancellationToken)
    {
        // The body is optional, so it is read here: an empty POST must not be refused for its missing content type.
        var (request, invalid) = await ReadOptionalJsonAsync<CompleteRecordingRequest>(context, "eventCount", l, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        if (request is { EventCount: not null, StepIds: not null })
        {
            return Invalid(l["Send eventCount or stepIds, not both."], "stepIds");
        }

        var recording = context.GetRecording();
        var result = request?.StepIds is { } stepIds
            ? await recordings.CompleteAsync(recording, stepIds, cancellationToken)
            : await recordings.CompleteAsync(recording, request?.EventCount, cancellationToken);
        var body = RecordingResponse.From(recording, urls, l);
        return result.Outcome switch
        {
            CompleteOutcome.Queued => TypedResults.Accepted($"/api/v1/recordings/{recording.Id}", body),
            CompleteOutcome.Invalid => Invalid(result.Error!, request?.StepIds is null ? "eventCount" : "stepIds"),
            CompleteOutcome.Incomplete => Closed(l, result.Error!, l["Some steps are missing."], Missing(result)),
            _ => Closed(l, result.Error!),
        };
    }

    private static Ok<RecordingResponse> GetAsync(HttpContext context, IPublicUrls urls, IStringLocalizer<SharedResource> l) =>
        TypedResults.Ok(RecordingResponse.From(context.GetRecording(), urls, l));

    private static Dictionary<string, object?> Missing(CompleteResult result) => result.MissingSequences is { } sequences
        ? new() { ["missingSequences"] = sequences }
        : new() { ["missingStepIds"] = result.MissingStepIds ?? [], ["missingImageStepIds"] = result.MissingImageStepIds ?? [] };

    /// <summary>An optional JSON body: none at all is fine; anything else must be JSON of the expected shape.</summary>
    private static async Task<(T? Body, ValidationProblem? Invalid)> ReadOptionalJsonAsync<T>(HttpContext context, string field, IStringLocalizer l, CancellationToken cancellationToken)
        where T : class
    {
        if (context.Request.ContentLength is not > 0 && context.Request.Headers.TransferEncoding.Count == 0)
        {
            return (null, null);
        }

        if (!context.Request.HasJsonContentType())
        {
            return (null, Invalid(l["Send the body as application/json, or send no body."], field));
        }

        try
        {
            return (await context.Request.ReadFromJsonAsync<T>(cancellationToken), null);
        }
        catch (JsonException)
        {
            return (null, Invalid(l["The body is not valid JSON."], field));
        }
    }

    /// <summary>The event JSON, sent either as a plain form field or as a JSON file part.</summary>
    private static async Task<string?> ReadEventPartAsync(IFormCollection form, CancellationToken cancellationToken)
    {
        if (form.TryGetValue(EventPart, out var value) && value.Count == 1)
        {
            return value[0] is { Length: <= MaxEventPartBytes } text ? text : null;
        }

        if (form.Files.GetFile(EventPart) is not { Length: > 0 and <= MaxEventPartBytes } file)
        {
            return null;
        }

        using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static ValidationProblem Invalid(string error, string field) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [error] });

    private static Conflict<ProblemDetails> Closed(IStringLocalizer l, string detail, string? title = null, IDictionary<string, object?>? extensions = null)
    {
        var problem = new ProblemDetails { Status = StatusCodes.Status409Conflict, Title = title ?? l["The recording is not accepting this change."], Detail = detail };
        foreach (var (key, value) in extensions ?? new Dictionary<string, object?>())
        {
            problem.Extensions[key] = value;
        }

        return TypedResults.Conflict(problem);
    }
}

/// <summary>Optional body of <c>POST /recordings</c> (recording API v1.1).</summary>
/// <param name="Source">
/// <c>browser</c> (the default), or <c>desktop</c> for the Windows desktop recorder, which the server takes while its
/// <c>Features:DesktopUpload</c> is on (DSK-06, ADR 0068) and refuses (400) otherwise.
/// </param>
/// <param name="ClientId">The client's id for the recording: starting again with it returns the same recording.</param>
public sealed record StartRecordingBody(string? Source, Guid? ClientId);

/// <summary>Optional body of <c>POST /recordings/{id}/complete</c>.</summary>
/// <param name="EventCount">v0.1: how many events the extension uploaded, numbered 1 to this.</param>
/// <param name="StepIds">v1.1: the ids of the steps the guide is made of.</param>
public sealed record CompleteRecordingRequest(int? EventCount, IReadOnlyList<Guid>? StepIds = null);

/// <summary>v1.1: how much of a screenshot sent in chunks has arrived.</summary>
public sealed record ImageChunkResponse(long ReceivedBytes, long TotalBytes, bool Complete);

/// <summary>PRV-04, PRV-05 and CAP-16 (ADR 0047): what the current workspace asks of the recorders that record into it.</summary>
/// <param name="StrictMode">Everyone who records into this workspace does so in strict mode.</param>
/// <param name="Detectors">What strict mode looks for on the person's computer.</param>
/// <param name="Selectors">CSS selectors whose elements are blurred in every screenshot and whose text stays out of steps.</param>
/// <param name="WindowNames">Windows the desktop recorder blurs and leaves out of steps, by a part of their title (ADR 0068).</param>
/// <param name="Sites">Blocked and allowed sites.</param>
public sealed record RecordingPolicyResponse(
    bool StrictMode,
    RecordingDetectorsResponse Detectors,
    IReadOnlyList<string> Selectors,
    IReadOnlyList<string> WindowNames,
    RecordingSitesResponse Sites)
{
    /// <summary>
    /// Controls the desktop recorder blurs and leaves out of steps, by their UI Automation name or automation id (ADR 0068;
    /// <c>apiMinorVersion</c> 4).
    /// </summary>
    public IReadOnlyList<string> ControlNames { get; init; } = [];

    public static RecordingPolicyResponse From(RecordingPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var detectors = policy.Detectors;
        return new RecordingPolicyResponse(
            policy.StrictMode,
            new RecordingDetectorsResponse(
                detectors.Enabled,
                detectors.Emails,
                detectors.Phones,
                detectors.CardNumbers,
                detectors.Ibans,
                detectors.ApiKeys,
                detectors.NationalIdFormats,
                [.. policy.Patterns.Select(p => new RecordingPatternResponse(p.RuleId, p.Pattern))]),
            policy.Selectors,
            policy.WindowNames,
            new RecordingSitesResponse(policy.BlockedSites, policy.AllowedSites))
        {
            ControlNames = policy.ControlNames,
        };
    }
}

/// <summary>
/// The detectors strict mode runs on the person's computer: each kind, the national ID formats and the workspace's own
/// patterns (.NET regular expressions, matched without regard to case). <paramref name="AutomaticRedaction"/> says whether
/// the server also finds and blurs sensitive data in new guides; strict mode uses these detectors either way.
/// </summary>
public sealed record RecordingDetectorsResponse(
    bool AutomaticRedaction,
    bool Emails,
    bool Phones,
    bool CardNumbers,
    bool Ibans,
    bool ApiKeys,
    IReadOnlyList<string> NationalIdFormats,
    IReadOnlyList<RecordingPatternResponse> Patterns);

/// <summary>One of the workspace's own patterns, by its rule's id.</summary>
public sealed record RecordingPatternResponse(Guid Id, string Pattern);

/// <summary>CAP-16: sites never recorded, and sites recorded (when there are any, only those), as <c>host</c> or <c>*.host</c>.</summary>
public sealed record RecordingSitesResponse(IReadOnlyList<string> Blocked, IReadOnlyList<string> Allowed);

/// <summary>A recording's state as the extension sees it.</summary>
public sealed record RecordingResponse(
    Guid Id,
    RecordingStatus Status,
    DateTime StartedUtc,
    Guid? GuideId,
    Uri? GuideUrl,
    Uri? EditorUrl,
    string? FailureReason)
{
    /// <summary>What made the recording (ADR 0045).</summary>
    public RecordingSource Source { get; init; }

    /// <summary>The recording as a client receives it; <paramref name="l"/> translates the stored failure reason (L10N-01).</summary>
    public static RecordingResponse From(Recording recording, IPublicUrls urls, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentNullException.ThrowIfNull(urls);
        var guideId = recording.Status == RecordingStatus.Complete ? recording.GuideId : null;
        return new RecordingResponse(
            recording.Id,
            recording.Status,
            recording.StartedUtc,
            guideId,
            guideId is { } id ? urls.Absolute($"/guides/{id}") : null,
            guideId is { } editId ? urls.Absolute($"/guides/{editId}/edit") : null,
            recording.Status == RecordingStatus.Failed ? l.Translate(recording.FailureReason) : null)
        {
            Source = recording.Source,
        };
    }
}
