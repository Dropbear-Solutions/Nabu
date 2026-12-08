using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nabu.IntegrationTests.Infrastructure;
using static Nabu.IntegrationTests.Library.BulkActionFixture;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// LIB-09 and SEC-15: a bulk action belongs to the person who started it. Anyone else, in the same workspace (workspace
/// owners included) or another, gets 404 for every route with a <c>{bulkActionId}</c>, through the browser and the API,
/// exactly as for one that does not exist. Every such route must be listed in <see cref="Routes"/>.
/// </summary>
public sealed class BulkActionIdorTests(BulkActionFixture app) : IClassFixture<BulkActionFixture>
{
    private static readonly string[] RouteList =
    [
        "GET /api/v1/bulk-actions/{bulkActionId}",
        "GET /api/v1/bulk-actions/{bulkActionId}/file",
    ];

    public static TheoryData<string> Routes => [.. RouteList];

    public static TheoryData<string, string> RoutesAndPeople => new(
        from route in RouteList
        from person in new[] { Eve, Olive, Mallory }
        select (route, person));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Every_route_that_takes_a_bulk_action_id_is_covered_and_needs_a_signed_in_member()
    {
        var endpoints = app.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.Parameters.Any(p => p.Name == "bulkActionId"))
            .ToList();

        endpoints.Should().NotBeEmpty();
        foreach (var endpoint in endpoints)
        {
            var template = "/" + endpoint.RoutePattern.RawText!.Trim('/').Replace("{bulkActionId:guid}", "{bulkActionId}", StringComparison.Ordinal);
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
            {
                RouteList.Should().Contain($"{method} {template}", "every bulk action route needs an access test");
            }

            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).Should().NotBeEmpty();
        }
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task The_person_who_started_it_gets_it(string route)
    {
        var id = await ExportOfEdAsync();

        (await SendAsync(app.Browser(Ed).Client, route, id)).StatusCode.Should().Be(HttpStatusCode.OK);
        using var bearer = await app.BearerAsync(Ed);
        (await SendAsync(bearer, route, id)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [MemberData(nameof(RoutesAndPeople))]
    public async Task Anyone_else_gets_404_in_the_browser(string route, string person)
    {
        var id = await ExportOfEdAsync();

        (await SendAsync(app.Browser(person).Client, route, id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [MemberData(nameof(RoutesAndPeople))]
    public async Task Anyone_else_gets_404_through_the_api(string route, string person)
    {
        var id = await ExportOfEdAsync();
        using var client = await app.BearerAsync(person);

        (await SendAsync(client, route, id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Anonymous_callers_get_401(string route)
    {
        var id = await ExportOfEdAsync();
        using var anonymous = new TestBrowser(app.Factory);

        (await SendAsync(anonymous.Client, route, id)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Another_persons_bulk_action_looks_exactly_like_one_that_does_not_exist()
    {
        var id = await ExportOfEdAsync();
        using var eve = await app.BearerAsync(Eve);

        var hidden = await SendAsync(eve, "GET /api/v1/bulk-actions/{bulkActionId}", id);
        var missing = await SendAsync(eve, "GET /api/v1/bulk-actions/{bulkActionId}", Guid.CreateVersion7());

        hidden.StatusCode.Should().Be(missing.StatusCode);
        var hiddenBody = await hidden.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var missingBody = await missing.Content.ReadFromJsonAsync<JsonElement>(Ct);
        hiddenBody.EnumerateObject().Where(p => p.Name != "traceId").Select(p => p.ToString())
            .Should().Equal(missingBody.EnumerateObject().Where(p => p.Name != "traceId").Select(p => p.ToString()));
        (await (await app.Browser(Eve).GetAsync(BulkActions.Path)).Content.ReadAsStringAsync(Ct)).Should().NotContain(id.ToString());
    }

    private Task<Guid> ExportOfEdAsync() => app.ExportOfEdAsync();

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string route, Guid id)
    {
        var parts = route.Split(' ', 2);
        using var request = new HttpRequestMessage(HttpMethod.Parse(parts[0]), new Uri(parts[1].Replace("{bulkActionId}", id.ToString(), StringComparison.Ordinal), UriKind.Relative));
        return await client.SendAsync(request, Ct);
    }
}
