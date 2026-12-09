using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nabu.Recorder.Core.Model;

namespace Nabu.Recorder.Core.Upload;

/// <summary>What the server says about itself (<c>GET /api/v1/server-info</c>, anonymous).</summary>
public sealed record ServerInfo(string Product, string Version, int ApiVersion, int ApiMinorVersion)
{
    /// <summary>The server takes recordings from the desktop recorder (<c>Features:DesktopUpload</c>); servers before it do not say.</summary>
    public bool DesktopRecorder { get; init; }

    /// <summary>Recording API v1.1 with the desktop fields (ADR 0068).</summary>
    public const int DesktopApiMinorVersion = 4;

    public bool TakesDesktopRecordings => string.Equals(Product, "Nabu", StringComparison.Ordinal) && ApiMinorVersion >= DesktopApiMinorVersion && DesktopRecorder;
}

/// <summary>The workspace's recording policy (<c>GET /api/v1/recordings/policy</c>, ADR 0047), as far as the desktop recorder uses it.</summary>
public sealed record RecordingPolicyDto
{
    public bool StrictMode { get; init; }

    public DetectorsDto? Detectors { get; init; }

    public IReadOnlyList<string> WindowNames { get; init; } = [];

    public IReadOnlyList<string> ControlNames { get; init; } = [];
}

public sealed record DetectorsDto(
    bool AutomaticRedaction,
    bool Emails,
    bool Phones,
    bool CardNumbers,
    bool Ibans,
    bool ApiKeys,
    IReadOnlyList<string> NationalIdFormats,
    IReadOnlyList<PatternDto> Patterns);

public sealed record PatternDto(Guid Id, string Pattern);

/// <summary>A recording as the server sees it.</summary>
public sealed record RecordingDto(Guid Id, string Status, Uri? EditorUrl, Uri? GuideUrl, string? FailureReason)
{
    public bool IsComplete => string.Equals(Status, "Complete", StringComparison.OrdinalIgnoreCase);

    public bool IsFailed => string.Equals(Status, "Failed", StringComparison.OrdinalIgnoreCase);
}

/// <summary>How much of a step the server has.</summary>
public sealed record StepStateDto(Guid Id, int Order, bool HasImage, long? ImageBytes, long? ReceivedBytes);

/// <summary>How much of a screenshot sent in chunks has arrived.</summary>
public sealed record ChunkStateDto(long ReceivedBytes, long TotalBytes, bool Complete);

/// <summary>
/// A call that did not succeed. <see cref="IsTransient"/>: try again later (no network, 408, 429, 5xx);
/// <see cref="NeedsSignIn"/>: the token was refused (401); otherwise the server refused the request for good.
/// </summary>
public sealed class RecordingApiException : Exception
{
    public RecordingApiException()
    {
    }

    public RecordingApiException(string message)
        : base(message)
    {
    }

    public RecordingApiException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public RecordingApiException(string message, HttpStatusCode? statusCode, TimeSpan? retryAfter = null, long? receivedBytes = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
        ReceivedBytes = receivedBytes;
    }

    /// <summary>Null when the server was not reached.</summary>
    public HttpStatusCode? StatusCode { get; }

    public TimeSpan? RetryAfter { get; }

    /// <summary>409 on a chunk that is not the next one: where the server's copy ends.</summary>
    public long? ReceivedBytes { get; }

    public bool IsTransient => StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int?)StatusCode >= 500;

    public bool NeedsSignIn => StatusCode == HttpStatusCode.Unauthorized;
}

/// <summary>
/// DSK-06 (ADR 0045, ADR 0068): recording API v1.1 as the desktop recorder calls it, with <c>source: desktop</c>. The
/// <see cref="HttpClient"/> has the server as its base address and sends the access token (a handler adds it).
/// </summary>
public sealed class RecordingApiClient(HttpClient http)
{
    /// <summary>The largest chunk of a screenshot sent at once; larger screenshots are sent in chunks that resume (NFR-07).</summary>
    public const int ChunkSize = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<ServerInfo> GetServerInfoAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, "api/v1/server-info"), cancellationToken);
        return await ReadAsync<ServerInfo>(response, cancellationToken);
    }

    public async Task<RecordingPolicyDto> GetPolicyAsync(Guid? workspaceId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(() => WithWorkspace(new HttpRequestMessage(HttpMethod.Get, "api/v1/recordings/policy"), workspaceId), cancellationToken);
        return await ReadAsync<RecordingPolicyDto>(response, cancellationToken);
    }

    /// <summary>Starts the recording, or finds it again by <paramref name="clientId"/> after a lost answer.</summary>
    public async Task<RecordingDto> StartAsync(Guid clientId, Guid? workspaceId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            () => WithWorkspace(new HttpRequestMessage(HttpMethod.Post, "api/v1/recordings") { Content = JsonContent.Create(new { source = "desktop", clientId }) }, workspaceId),
            cancellationToken);
        return await ReadAsync<RecordingDto>(response, cancellationToken);
    }

    public async Task<RecordingDto> GetAsync(Guid recordingId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"api/v1/recordings/{recordingId}"), cancellationToken);
        return await ReadAsync<RecordingDto>(response, cancellationToken);
    }

    /// <summary>
    /// Uploads a step by its id: with its screenshot when it is small, else announcing its size (the screenshot follows
    /// in chunks). Sending the same step again replaces its event and keeps what arrived of its screenshot.
    /// </summary>
    public async Task<StepStateDto> PutStepAsync(Guid recordingId, Guid stepId, DesktopEvent @event, byte[]? png, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(@event);
        using var response = await SendAsync(
            () =>
            {
                var form = new MultipartFormDataContent { { new StringContent(@event.ToJson(), Encoding.UTF8), "event" } };
                if (png is { Length: <= ChunkSize })
                {
                    var image = new ByteArrayContent(png);
                    image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                    form.Add(image, "image", "step.png");
                }
                else if (png is not null)
                {
                    form.Add(new StringContent(png.LongLength.ToString(CultureInfo.InvariantCulture)), "imageBytes");
                }

                return new HttpRequestMessage(HttpMethod.Put, $"api/v1/recordings/{recordingId}/steps/{stepId}") { Content = form };
            },
            cancellationToken);
        return await ReadAsync<StepStateDto>(response, cancellationToken);
    }

    /// <summary>Sends the screenshot of a step that announced its size, in chunks, from where the server's copy ends.</summary>
    public async Task SendImageAsync(Guid recordingId, Guid stepId, byte[] png, long receivedBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(png);
        var offset = receivedBytes;
        while (offset < png.LongLength)
        {
            var length = (int)Math.Min(ChunkSize, png.LongLength - offset);
            var start = offset;
            try
            {
                using var response = await SendAsync(
                    () =>
                    {
                        var content = new ByteArrayContent(png, (int)start, length);
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        content.Headers.ContentRange = new ContentRangeHeaderValue(start, start + length - 1, png.LongLength);
                        return new HttpRequestMessage(HttpMethod.Put, $"api/v1/recordings/{recordingId}/steps/{stepId}/image") { Content = content };
                    },
                    cancellationToken);
                var state = await ReadAsync<ChunkStateDto>(response, cancellationToken);
                if (state.Complete)
                {
                    return;
                }

                offset = Math.Max(state.ReceivedBytes, start + length);
            }
            catch (RecordingApiException e) when (e.StatusCode == HttpStatusCode.Conflict && e.ReceivedBytes is { } received && received != start)
            {
                // Not the next chunk (an answer was lost): continue from where the server's copy ends.
                offset = received;
            }
        }
    }

    /// <summary>Completes the recording with the steps the guide is made of, in any order (the server orders them).</summary>
    public async Task<RecordingDto> CompleteAsync(Guid recordingId, IReadOnlyList<Guid> stepIds, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"api/v1/recordings/{recordingId}/complete") { Content = JsonContent.Create(new { stepIds }) },
            cancellationToken);
        return await ReadAsync<RecordingDto>(response, cancellationToken);
    }

    private static HttpRequestMessage WithWorkspace(HttpRequestMessage request, Guid? workspaceId)
    {
        if (workspaceId is { } id)
        {
            request.Headers.Add("X-Nabu-Workspace", id.ToString());
        }

        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        using (var message = request())
        {
            try
            {
                response = await http.SendAsync(message, cancellationToken);
            }
            catch (HttpRequestException e)
            {
                throw new RecordingApiException("The server could not be reached.", statusCode: null, innerException: e);
            }
            catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RecordingApiException("The server did not answer in time.", statusCode: null, innerException: e);
            }
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            var retryAfter = response.Headers.RetryAfter is { } header
                ? header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null)
                : null;
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new RecordingApiException(Describe(response.StatusCode, body), response.StatusCode, retryAfter, ReceivedBytes(body));
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new RecordingApiException("The server's answer was empty.", response.StatusCode);
        }
        catch (JsonException e)
        {
            throw new RecordingApiException("The server's answer could not be read. Is this a Nabu server?", response.StatusCode, innerException: e);
        }
    }

    /// <summary>The problem's title and first error, without anything of the request.</summary>
    private static string Describe(HttpStatusCode status, string body)
    {
        try
        {
            using var problem = JsonDocument.Parse(body);
            var root = problem.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in errors.EnumerateObject())
                {
                    if (field.Value.ValueKind == JsonValueKind.Array && field.Value.GetArrayLength() > 0)
                    {
                        return field.Value[0].GetString() ?? status.ToString();
                    }
                }
            }

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("detail", out var detail) && detail.GetString() is { Length: > 0 } text)
            {
                return text;
            }
        }
        catch (JsonException)
        {
        }

        return $"The server answered {(int)status} ({status}).";
    }

    private static long? ReceivedBytes(string body)
    {
        try
        {
            using var problem = JsonDocument.Parse(body);
            return problem.RootElement.ValueKind == JsonValueKind.Object && problem.RootElement.TryGetProperty("receivedBytes", out var received) && received.TryGetInt64(out var value)
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
