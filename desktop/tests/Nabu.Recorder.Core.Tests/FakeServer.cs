using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Nabu.Recorder.Core.Model;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// Recording API v1.1 as the server answers it (ADR 0045), in memory: idempotent starts and steps, chunked screenshots
/// that must arrive in order, and completion by step ids. <see cref="Failures"/> are answered first, one per request.
/// </summary>
internal sealed class FakeServer : HttpMessageHandler
{
    public static readonly Uri Address = new("https://nabu.example.com/");

    private readonly Dictionary<Guid, Guid> _recordings = [];

    public Queue<Func<HttpResponseMessage>> Failures { get; } = new();

    public Dictionary<Guid, (DesktopEvent Event, byte[]? Image, long? Announced)> Steps { get; } = [];

    public List<(string Method, string Path)> Calls { get; } = [];

    public List<Guid>? CompletedStepIds { get; private set; }

    public string? LastAuthorization { get; private set; }

    /// <summary>Called first for each request with the requests before it counted; an answer (or exception) replaces the server's.</summary>
    public Func<HttpRequestMessage, int, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>PUT of a step says nothing of its screenshot arrived (an answer from before a lost chunk).</summary>
    public bool ReportNothingReceived { get; set; }

    /// <summary>Whether GET /recordings/{id} says the guide is made.</summary>
    public bool GuideMade { get; set; } = true;

    public HttpClient Client() => new(this, disposeHandler: false) { BaseAddress = Address };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        Calls.Add((request.Method.Method, path));
        LastAuthorization = request.Headers.Authorization?.ToString();
        if (Failures.TryDequeue(out var failure))
        {
            return failure();
        }

        if (Intercept?.Invoke(request, Calls.Count - 1) is { } intercepted)
        {
            return intercepted;
        }

        var parts = path.Trim('/').Split('/');
        if (request.Method == HttpMethod.Post && path == "/api/v1/recordings")
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            body.GetProperty("source").GetString().Should().Be("desktop");
            var clientId = body.GetProperty("clientId").GetGuid();
            var created = !_recordings.ContainsKey(clientId);
            if (created)
            {
                _recordings[clientId] = Guid.NewGuid();
            }

            return Json(created ? HttpStatusCode.Created : HttpStatusCode.OK, Recording(_recordings[clientId], "Uploading"));
        }

        if (request.Method == HttpMethod.Put && parts is [_, _, "recordings", _, "steps", var step])
        {
            var stepId = Guid.Parse(step);
            DesktopEvent? @event = null;
            byte[]? image = null;
            long? announced = null;
            foreach (var part in (MultipartFormDataContent)request.Content!)
            {
                switch (part.Headers.ContentDisposition!.Name!.Trim('"'))
                {
                    case "event":
                        @event = DesktopEvent.FromJson(await part.ReadAsStringAsync(cancellationToken));
                        break;
                    case "image":
                        image = await part.ReadAsByteArrayAsync(cancellationToken);
                        break;
                    case "imageBytes":
                        announced = long.Parse(await part.ReadAsStringAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
                        break;
                }
            }

            if (@event!.App.ProcessName == "refused")
            {
                return Problem(HttpStatusCode.BadRequest, new { errors = new { @event = new[] { "The event is not valid." } } });
            }

            var previous = Steps.TryGetValue(stepId, out var existing) ? existing.Image : null;
            Steps[stepId] = (@event, image ?? (announced is not null ? previous ?? [] : previous), announced);
            var received = Steps[stepId].Image?.LongLength ?? 0;
            return Json(HttpStatusCode.OK, new { id = stepId, order = @event.Order, hasImage = image is not null, imageBytes = announced, receivedBytes = announced is null ? (long?)null : ReportNothingReceived ? 0 : received });
        }

        if (request.Method == HttpMethod.Put && parts is [_, _, "recordings", _, "steps", var chunked, "image"])
        {
            var stepId = Guid.Parse(chunked);
            var range = request.Content!.Headers.ContentRange!;
            var (stored, total) = (Steps[stepId].Image ?? [], Steps[stepId].Announced!.Value);
            if (range.From != stored.LongLength)
            {
                return Problem(HttpStatusCode.Conflict, new { title = "This part of the screenshot is not the next one.", receivedBytes = stored.LongLength, totalBytes = total });
            }

            var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var image = stored.Concat(bytes).ToArray();
            Steps[stepId] = Steps[stepId] with { Image = image };
            return Json(HttpStatusCode.OK, new { receivedBytes = image.LongLength, totalBytes = total, complete = image.LongLength == total });
        }

        if (request.Method == HttpMethod.Post && parts is [_, _, "recordings", var completed, "complete"])
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            CompletedStepIds = [.. body.GetProperty("stepIds").EnumerateArray().Select(e => e.GetGuid())];
            return Json(HttpStatusCode.Accepted, Recording(Guid.Parse(completed), "Generating"));
        }

        if (request.Method == HttpMethod.Get && parts is [_, _, "recordings", var id] && Guid.TryParse(id, out var recordingId))
        {
            return Json(HttpStatusCode.OK, GuideMade && CompletedStepIds is not null ? Recording(recordingId, "Complete", editor: true) : Recording(recordingId, "Generating"));
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public static HttpResponseMessage Unavailable(TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        if (retryAfter is { } after)
        {
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(after);
        }

        return response;
    }

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status);

    private static object Recording(Guid id, string status, bool editor = false) => new
    {
        id,
        status,
        startedUtc = DateTime.UtcNow,
        guideId = editor ? id : (Guid?)null,
        guideUrl = editor ? new Uri(Address, $"guides/{id}") : null,
        editorUrl = editor ? new Uri(Address, $"guides/{id}/edit") : null,
        failureReason = (string?)null,
        source = "Desktop",
    };

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };

    private static HttpResponseMessage Problem(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };
}
