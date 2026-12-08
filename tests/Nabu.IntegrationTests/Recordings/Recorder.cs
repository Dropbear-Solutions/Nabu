using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Recordings;

/// <summary>Plays the browser extension's part in CAP-08: start, upload events with screenshots, complete.</summary>
public static class Recorder
{
    public const string PageUrl = "https://expenses.example.com/claims";
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
    private static readonly object Viewport = new { width = 1280, height = 720 };

    public static object Navigate(int sequence, string url = PageUrl, string title = "Expenses") => new
    {
        version = 1,
        sequence,
        type = "navigate",
        timestamp = At(sequence),
        url,
        title,
        viewport = Viewport,
        devicePixelRatio = 1,
    };

    public static object Click(int sequence, string label, string selector, string tag = "button", string? inputType = null, string url = PageUrl, string title = "Expenses") => new
    {
        version = 1,
        sequence,
        type = "click",
        timestamp = At(sequence),
        url,
        title,
        viewport = Viewport,
        devicePixelRatio = 1,
        target = new { tag, label, selector, inputType, boundingBox = new { x = 100, y = 50, width = 80, height = 30 } },
    };

    public static object Input(
        int sequence, string label, string selector, string? value, string inputType = "text", string? autocomplete = null, string? text = null, bool masked = false, string url = PageUrl, string title = "Expenses") => new
    {
        version = 1,
        sequence,
        type = "input",
        timestamp = At(sequence),
        url,
        title,
        viewport = Viewport,
        devicePixelRatio = 1,
        target = new { tag = "input", label, text, selector, inputType, autocomplete, boundingBox = new { x = 100, y = 120, width = 200, height = 30 } },
        value,
        masked,
    };

    public static object BlankClick(int sequence) => new
    {
        version = 1,
        sequence,
        type = "click",
        timestamp = At(sequence),
        url = PageUrl,
        target = new { tag = "body", boundingBox = new { x = 0, y = 0, width = 1280, height = 720 } },
    };

    public static byte[] Screenshot() => TestImages.Png(1280, 720);

    public static async Task<Guid> StartAsync(HttpClient client, Guid? workspaceId = null)
    {
        var response = await SendStartAsync(client, workspaceId);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var body = await response.Content.ReadFromJsonAsync<RecordingDto>(TestContext.Current.CancellationToken);
        body!.Status.Should().Be("Uploading");
        return body.Id;
    }

    public static async Task<HttpResponseMessage> SendStartAsync(HttpClient client, Guid? workspaceId = null, string? antiforgery = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/recordings");
        if (workspaceId is { } id)
        {
            request.Headers.Add("X-Nabu-Workspace", id.ToString());
        }

        AddAntiforgery(request, antiforgery);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public static async Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid recordingId, object? @event, byte[]? image = null, string? antiforgery = null, bool eventAsFile = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/recordings/{recordingId}/steps") { Content = Form(@event, image, eventAsFile) };
        AddAntiforgery(request, antiforgery);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public static async Task UploadAllAsync(HttpClient client, Guid recordingId, params object[] events)
    {
        foreach (var e in events)
        {
            var response = await UploadAsync(client, recordingId, e, Screenshot());
            response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
    }

    public static async Task<HttpResponseMessage> CompleteAsync(HttpClient client, Guid recordingId, int? eventCount = null, string? antiforgery = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/recordings/{recordingId}/complete");
        if (eventCount is { } count)
        {
            request.Content = JsonContent.Create(new { eventCount = count });
        }

        AddAntiforgery(request, antiforgery);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public static async Task<RecordingDto> GetAsync(HttpClient client, Guid recordingId)
    {
        var response = await client.GetAsync(new Uri($"/api/v1/recordings/{recordingId}", UriKind.Relative), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<RecordingDto>(TestContext.Current.CancellationToken))!;
    }

    /// <summary>Records, completes and generates a guide; returns the finished recording.</summary>
    public static async Task<RecordingDto> RecordGuideAsync(NabuAppFactory factory, HttpClient client, params object[] events)
    {
        var id = await StartAsync(client);
        await UploadAllAsync(client, id, events);
        (await CompleteAsync(client, id, events.Length)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await factory.RunJobsAsync();
        return await GetAsync(client, id);
    }

    public static MultipartFormDataContent Form(object? @event, byte[]? image, bool eventAsFile = false)
    {
        var form = new MultipartFormDataContent();
        if (@event is not null)
        {
            var json = @event as string ?? JsonSerializer.Serialize(@event);
            if (eventAsFile)
            {
                var part = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
                part.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                form.Add(part, "event", "event.json");
            }
            else
            {
                form.Add(new StringContent(json, Encoding.UTF8), "event");
            }
        }

        if (image is not null)
        {
            var part = new ByteArrayContent(image);
            part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(part, "image", "step.png");
        }

        return form;
    }

    /// <summary>Counts the event rows the server holds for a recording.</summary>
    public static Task<int> EventCountAsync(NabuAppFactory factory, Guid recordingId) =>
        GuideData.QueryAsync(factory, db => db.RecordingEvents.CountAsync(e => e.RecordingId == recordingId, TestContext.Current.CancellationToken));

    /// <summary>Recording API v1.1 (ADR 0045): an event of format version 2, which carries its order explicitly.</summary>
    public static Dictionary<string, object?> V2(object v1Event, int order)
    {
        var json = JsonSerializer.SerializeToElement(v1Event);
        var result = json.EnumerateObject().Where(p => p.Name != "sequence").ToDictionary(p => p.Name, p => (object?)p.Value);
        result["version"] = 2;
        result["order"] = order;
        return result;
    }

    /// <summary>A v1.1 start: the source and the client's own id for the recording.</summary>
    public static async Task<HttpResponseMessage> SendStartV11Async(HttpClient client, object body, Guid? workspaceId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/recordings") { Content = JsonContent.Create(body) };
        if (workspaceId is { } id)
        {
            request.Headers.Add("X-Nabu-Workspace", id.ToString());
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public static async Task<Guid> StartV11Async(HttpClient client, Guid? clientId = null)
    {
        var response = await SendStartV11Async(client, new { source = "browser", clientId = clientId ?? Guid.NewGuid() });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return (await response.Content.ReadFromJsonAsync<RecordingDto>(TestContext.Current.CancellationToken))!.Id;
    }

    /// <summary>v1.1: uploads step <paramref name="stepId"/> with its screenshot, or with the size of one sent in chunks.</summary>
    public static async Task<HttpResponseMessage> PutStepAsync(HttpClient client, Guid recordingId, Guid stepId, object? @event, byte[]? image = null, long? imageBytes = null, string? antiforgery = null)
    {
        var form = Form(@event, image);
        if (imageBytes is { } size)
        {
            form.Add(new StringContent(size.ToString(System.Globalization.CultureInfo.InvariantCulture)), "imageBytes");
        }

        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/recordings/{recordingId}/steps/{stepId}") { Content = form };
        AddAntiforgery(request, antiforgery);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>v1.1: uploads <paramref name="length"/> bytes of <paramref name="image"/> from <paramref name="start"/>.</summary>
    public static async Task<HttpResponseMessage> PutChunkAsync(HttpClient client, Guid recordingId, Guid stepId, byte[] image, long start, int length, string? antiforgery = null)
    {
        var content = new ByteArrayContent(image, (int)start, length);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, start + length - 1, image.Length);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/recordings/{recordingId}/steps/{stepId}/image") { Content = content };
        AddAntiforgery(request, antiforgery);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public static async Task<HttpResponseMessage> CompleteV11Async(HttpClient client, Guid recordingId, params Guid[] stepIds)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/recordings/{recordingId}/complete") { Content = JsonContent.Create(new { stepIds }) };
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static string At(int sequence) => Start.AddSeconds(sequence * 5).ToString("O");

    private static void AddAntiforgery(HttpRequestMessage request, string? token)
    {
        if (token is not null)
        {
            request.Headers.Add("RequestVerificationToken", token);
        }
    }
}

public sealed record RecordingDto(Guid Id, string Status, DateTime StartedUtc, Guid? GuideId, Uri? GuideUrl, Uri? EditorUrl, string? FailureReason);
