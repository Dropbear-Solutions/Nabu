using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Workspaces;

namespace Nabu.IntegrationTests.Platform;

/// <summary>
/// EXT-01 and EXT-02 (ADR 0064): the OpenAPI document describes the API for anyone, with its bearer tokens and its
/// versioning policy, and marks calls that have a replacement deprecated. Those calls keep working in version 1 and
/// answer with a <c>Deprecation</c> header (RFC 9745) and a <c>Link</c> to the replacement for the same item.
/// </summary>
public sealed class ApiVersioningTests(ApiKeyFixture app) : IClassFixture<ApiKeyFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_openapi_document_describes_tokens_versioning_and_deprecations()
    {
        using var anonymous = app.Factory.CreateClient();
        var document = await anonymous.GetFromJsonAsync<JsonElement>("/openapi/v1.json", Ct);

        var info = document.GetProperty("info");
        info.GetProperty("title").GetString().Should().Be("Nabu API");
        info.GetProperty("version").GetString().Should().Be("v1");
        info.GetProperty("description").GetString().Should().Contain("/api/v2").And.Contain("X-Nabu-Workspace").And.Contain("Deprecation").And.Contain("Sunset");
        var bearer = document.GetProperty("components").GetProperty("securitySchemes").GetProperty("Bearer");
        bearer.GetProperty("type").GetString().Should().Be("http");
        bearer.GetProperty("scheme").GetString().Should().Be("bearer");
        document.GetProperty("security").EnumerateArray().Should().ContainSingle().Which.TryGetProperty("Bearer", out _).Should().BeTrue();

        var paths = document.GetProperty("paths");
        var shares = paths.GetProperty("/api/v1/guides/{guideId}/shares").GetProperty("get");
        shares.GetProperty("deprecated").GetBoolean().Should().BeTrue();
        shares.GetProperty("description").GetString().Should().Be("Deprecated since 2026-12-08: use /api/v1/guides/{guideId}/access.");
        paths.GetProperty("/api/v1/guides/{guideId}/shares/{userId}").GetProperty("put").GetProperty("deprecated").GetBoolean().Should().BeTrue();
        paths.GetProperty("/api/v1/guides/{guideId}/access").GetProperty("get").TryGetProperty("deprecated", out _).Should().BeFalse();

        paths.GetProperty("/api/v1/server-info").GetProperty("get").GetProperty("security").GetArrayLength().Should().Be(0, "anyone may call it");
        paths.GetProperty("/api/v1/me").GetProperty("get").TryGetProperty("security", out _).Should().BeFalse("it needs the document's bearer token");

        // SEC-08 (ADR 0084): each call names the scope a token needs, and the bearer scheme lists them all.
        static IEnumerable<string?> Scopes(JsonElement operation) =>
            operation.GetProperty("security").EnumerateArray().Single().GetProperty("Bearer").EnumerateArray().Select(s => s.GetString());
        Scopes(paths.GetProperty("/api/v1/pages/{pageId}").GetProperty("get")).Should().Equal("pages:read");
        Scopes(paths.GetProperty("/api/v1/guides/{guideId}").GetProperty("get")).Should().Equal("guides:read");
        Scopes(paths.GetProperty("/api/v1/workspace/members").GetProperty("get")).Should().Equal("admin");
        bearer.GetProperty("description").GetString().Should().Contain("`admin`").And.Contain("`pages:write`").And.NotContain("workspace:admin");

        var untagged = paths.EnumerateObject()
            .SelectMany(p => p.Value.EnumerateObject().Where(o => o.Value.ValueKind == JsonValueKind.Object).Select(o => (Path: p.Name, Method: o.Name, Operation: o.Value)))
            .Where(o => !o.Operation.TryGetProperty("tags", out var tags) || tags.GetArrayLength() != 1 || tags[0].GetString() is "Nabu.Web" or "Nabu API v1")
            .Select(o => $"{o.Method} {o.Path}");
        untagged.Should().BeEmpty("every call is in one group of the reference");

        foreach (var path in new[]
        {
            "/api/v1/workspace/members", "/api/v1/workspace/members/{userId}/role", "/api/v1/workspace/members/{userId}/deactivate",
            "/api/v1/workspace/members/{userId}/reactivate", "/api/v1/workspace/members/{userId}/sign-out", "/api/v1/workspace/invitations", "/api/v1/workspace/invitations/{invitationId}",
            "/api/v1/workspace/teams", "/api/v1/workspace/teams/{teamId}", "/api/v1/workspace/teams/{teamId}/members/{userId}",
        })
        {
            paths.TryGetProperty(path, out _).Should().BeTrue(path);
        }
    }

    [Fact]
    public async Task Deprecated_calls_keep_working_and_name_their_replacement()
    {
        var guide = await app.Factory.CreateGuideAsync(ApiKeyFixture.OwnerEmail, "Versioned guide");

        var old = await app.Owner.ApiGetAsync($"/api/v1/guides/{guide.Id}/shares");
        old.StatusCode.Should().Be(HttpStatusCode.OK, await old.Content.ReadAsStringAsync(Ct));
        old.Headers.GetValues("Deprecation").Should().Equal("@1796688000");
        if (Nabu.Web.Endpoints.ApiVersions.Version1Sunset is { } sunset)
        {
            // From the release that brings /api/v2: the day version 1 may stop, as an HTTP date (RFC 8594).
            old.Headers.GetValues("Sunset").Should().Equal(new DateTimeOffset(sunset.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToString("r", System.Globalization.CultureInfo.InvariantCulture));
            old.Headers.GetValues("Link").Should().Contain($"</api/v1/guides/{guide.Id}/access>; rel=\"successor-version\"").And.Contain("</developers/api>; rel=\"sunset\"; type=\"text/html\"");
        }
        else
        {
            old.Headers.Contains("Sunset").Should().BeFalse("version 1 has no end yet, so nothing deprecated in it has one (ADR 0064)");
            old.Headers.GetValues("Link").Should().Equal($"</api/v1/guides/{guide.Id}/access>; rel=\"successor-version\"");
        }

        var current = await app.Owner.ApiGetAsync($"/api/v1/guides/{guide.Id}/access");
        current.StatusCode.Should().Be(HttpStatusCode.OK);
        current.Headers.Contains("Deprecation").Should().BeFalse();
        current.Headers.Contains("Link").Should().BeFalse();
        current.Headers.Contains("Sunset").Should().BeFalse();
    }
}
