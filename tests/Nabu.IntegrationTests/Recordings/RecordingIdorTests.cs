using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Workspaces;
using static Nabu.IntegrationTests.Recordings.Recorder;

namespace Nabu.IntegrationTests.Recordings;

/// <summary>
/// CAP-08 and SEC-15: a recording belongs to the person who made it. Anyone else, in the same workspace or another,
/// gets 404 through the browser or the API and changes nothing. Every route with a <c>{recordingId}</c> must be
/// listed in <see cref="Routes"/>; routes of recording API v1.1 (ADR 0045) name a step Ed really uploaded.
/// </summary>
public sealed class RecordingIdorTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    /// <summary>The v1.1 step in Ed's recording: it announced a screenshot of <see cref="AnnouncedBytes"/> bytes.</summary>
    private static readonly Guid StepOfEd = Guid.Parse("0b9b3c2e-6f0e-4d4e-9a39-6c1f5b0e7d21");
    private const int AnnouncedBytes = 100;

    private static readonly Dictionary<string, Func<HttpContent?>> RouteBodies = new()
    {
        ["GET /api/v1/recordings/{recordingId}"] = () => null,
        ["POST /api/v1/recordings/{recordingId}/steps"] = () => Form(Click(2, "Injected", "#x"), Screenshot()),
        ["PUT /api/v1/recordings/{recordingId}/steps/{stepId}"] = () => Form(V2(Click(5, "Injected", "#x"), order: 5), Screenshot()),
        ["PUT /api/v1/recordings/{recordingId}/steps/{stepId}/image"] = () =>
        {
            var chunk = new ByteArrayContent(new byte[AnnouncedBytes]);
            chunk.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, AnnouncedBytes - 1, AnnouncedBytes);
            return chunk;
        },
        ["POST /api/v1/recordings/{recordingId}/complete"] = () => JsonContent.Create(new { eventCount = 1 }),
    };

    public static TheoryData<string> Routes => [.. RouteBodies.Keys];

    public static TheoryData<string, string> RoutesAndPeople => new(
        from route in RouteBodies.Keys
        from person in new[] { GuideFixture.Eve, GuideFixture.Ada, GuideFixture.Mallory }
        select (route, person));

    [Fact]
    public void Every_route_that_takes_a_recording_id_is_covered_and_requires_the_owner_policy()
    {
        var endpoints = app.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.Parameters.Any(p => p.Name == "recordingId"))
            .ToList();

        endpoints.Should().NotBeEmpty();
        foreach (var endpoint in endpoints)
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
            var template = "/" + endpoint.RoutePattern.RawText!.TrimStart('/')
                .Replace("{recordingId:guid}", "{recordingId}", StringComparison.Ordinal)
                .Replace("{stepId:guid}", "{stepId}", StringComparison.Ordinal);
            foreach (var method in methods)
            {
                RouteBodies.Should().ContainKey($"{method} {template}", "every recording route needs an access test");
            }

            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy)
                .Should().Contain(Policies.RecordingOwner, $"{endpoint.DisplayName} must check who owns the recording");
        }
    }

    [Theory]
    [MemberData(nameof(RoutesAndPeople))]
    public async Task Someone_else_gets_404_through_the_api_and_nothing_changes(string route, string person)
    {
        var id = await RecordingOfEdAsync();
        using var client = await app.BearerAsync(person);

        (await SendAsync(client, route, id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertUnchangedAsync(id);
    }

    [Theory]
    [MemberData(nameof(RoutesAndPeople))]
    public async Task Someone_else_gets_404_in_the_browser_and_nothing_changes(string route, string person)
    {
        var id = await RecordingOfEdAsync();
        var browser = app.Browser(person);

        (await SendAsync(browser.Client, route, id, await browser.AntiforgeryTokenAsync())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertUnchangedAsync(id);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Anonymous_callers_get_401(string route)
    {
        var id = await RecordingOfEdAsync();
        using var anonymous = new TestBrowser(app.Factory);

        (await SendAsync(anonymous.Client, route, id)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await AssertUnchangedAsync(id);
    }

    [Fact]
    public async Task Another_persons_recording_looks_exactly_like_one_that_does_not_exist()
    {
        var id = await RecordingOfEdAsync();
        using var eve = await app.BearerAsync(GuideFixture.Eve);

        var hidden = await SendAsync(eve, "GET /api/v1/recordings/{recordingId}", id);
        var missing = await SendAsync(eve, "GET /api/v1/recordings/{recordingId}", Guid.CreateVersion7());

        hidden.StatusCode.Should().Be(missing.StatusCode);
        var hiddenBody = await hidden.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var missingBody = await missing.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        hiddenBody.EnumerateObject().Where(p => p.Name != "traceId").Select(p => p.ToString())
            .Should().Equal(missingBody.EnumerateObject().Where(p => p.Name != "traceId").Select(p => p.ToString()));
    }

    private async Task<Guid> RecordingOfEdAsync()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartAsync(ed);
        await UploadAllAsync(ed, id, Click(1, "Save", "#save"));
        (await PutStepAsync(ed, id, StepOfEd, V2(Click(5, "Approve", "#approve"), order: 5), imageBytes: AnnouncedBytes)).StatusCode.Should().Be(HttpStatusCode.OK);
        return id;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string route, Guid id, string? antiforgery = null)
    {
        var parts = route.Split(' ', 2);
        var path = parts[1].Replace("{recordingId}", id.ToString(), StringComparison.Ordinal).Replace("{stepId}", StepOfEd.ToString(), StringComparison.Ordinal);
        using var request = new HttpRequestMessage(HttpMethod.Parse(parts[0]), path)
        {
            Content = RouteBodies[route](),
        };
        if (antiforgery is not null)
        {
            request.Headers.Add("RequestVerificationToken", antiforgery);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private async Task AssertUnchangedAsync(Guid id)
    {
        var recording = await GuideData.QueryAsync(app.Factory, db => db.Recordings.AsNoTracking().SingleAsync(r => r.Id == id, TestContext.Current.CancellationToken));
        recording.Status.Should().Be(RecordingStatus.Uploading);
        (await EventCountAsync(app.Factory, id)).Should().Be(2);
        var step = await GuideData.QueryAsync(app.Factory, db => db.RecordingEvents.AsNoTracking().SingleAsync(e => e.RecordingId == id && e.ClientId == StepOfEd, TestContext.Current.CancellationToken));
        step.EventJson.Should().NotContain("Injected");
        (step.ImageBlobKey, step.ImageReceivedBytes).Should().Be((null, 0L));
    }
}
