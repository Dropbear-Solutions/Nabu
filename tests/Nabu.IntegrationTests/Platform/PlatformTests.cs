using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Data;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Platform;

/// <summary>Milestone 1: health checks (DEP-07), migrations (DEP-05), security headers (SEC-14) and the API surface.</summary>
public sealed class PlatformTests(AppFixture app) : IClassFixture<AppFixture>
{
    private readonly HttpClient _client = app.Factory.CreateClient();

    [Fact]
    public async Task Liveness_is_healthy()
    {
        var response = await _client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Readiness_checks_database_and_blob_store()
    {
        var response = await _client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be("Healthy");
    }

    [Fact]
    public async Task Startup_applies_migrations_and_rerunning_is_a_no_op()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqlConnection(app.Factory.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("SELECT COUNT(*) FROM [__EFMigrationsHistory]", connection);
        ((int)(await command.ExecuteScalarAsync(ct))!).Should().BeGreaterThan(0);

        await app.Factory.Services.GetRequiredService<DatabaseMigrator>().MigrateAsync(ct);
    }

    [Fact]
    public async Task Sql_server_has_full_text_search_installed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqlConnection(app.Factory.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("SELECT CAST(FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') AS int)", connection);
        ((int)(await command.ExecuteScalarAsync(ct))!).Should().Be(1);
    }

    [Fact]
    public async Task Pages_send_strict_security_headers()
    {
        var response = await _client.GetAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        csp.Should().Contain("default-src 'self'")
            .And.Contain("frame-ancestors 'self'")
            .And.Contain("object-src 'none'")
            .And.MatchRegex("script-src 'self' 'nonce-[A-Za-z0-9+/=]+'")
            .And.NotContain("unsafe-inline")
            .And.NotContain("unsafe-eval");
        response.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        response.Headers.GetValues("Referrer-Policy").Single().Should().Be("same-origin");
        response.Headers.Contains("Permissions-Policy").Should().BeTrue();
    }

    [Fact]
    public async Task Responses_are_not_stored_unless_they_say_so_and_https_responses_send_a_year_of_hsts()
    {
        // NFR-09 (ADR 0073): ASVS 14.3.2, 3.4.1 and 3.4.3.
        var ct = TestContext.Current.CancellationToken;
        using var https = app.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://nabu.example/") });

        var page = await https.GetAsync(new Uri("/Account/Login", UriKind.Relative), ct);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        page.Headers.CacheControl!.NoStore.Should().BeTrue();
        page.Headers.GetValues("Strict-Transport-Security").Single().Should().Be("max-age=31536000; includeSubDomains");
        page.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("base-uri 'none'").And.Contain("object-src 'none'");

        var api = await https.GetAsync(new Uri("/api/v1/server-info", UriKind.Relative), ct);
        api.Headers.CacheControl!.NoStore.Should().BeTrue();

        // Static files say how they may be cached, and keep that.
        var css = await https.GetAsync(new Uri("/css/site.css", UriKind.Relative), ct);
        css.StatusCode.Should().Be(HttpStatusCode.OK);
        css.Headers.CacheControl!.NoStore.Should().BeFalse();

        // ASVS 13.4.6: Kestrel does not name itself.
        app.Factory.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.AddServerHeader.Should().BeFalse();
    }

    [Theory]
    [InlineData("TRACE")]
    [InlineData("TRACK")]
    public async Task Trace_and_track_are_refused(string method)
    {
        // NFR-09 (ADR 0073): ASVS 13.4.4.
        var ct = TestContext.Current.CancellationToken;
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri("/", UriKind.Relative));
        request.Headers.Add("X-Echo-Me", "secret");

        var response = await _client.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await response.Content.ReadAsStringAsync(ct)).Should().NotContain("secret");
    }

    [Fact]
    public async Task Csp_nonce_changes_per_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = (await _client.GetAsync(new Uri("/", UriKind.Relative), ct)).Headers.GetValues("Content-Security-Policy").Single();
        var second = (await _client.GetAsync(new Uri("/", UriKind.Relative), ct)).Headers.GetValues("Content-Security-Policy").Single();
        first.Should().NotBe(second);
    }

    [Fact]
    public async Task Server_info_identifies_nabu()
    {
        var info = await _client.GetFromJsonAsync<ServerInfoDto>(new Uri("/api/v1/server-info", UriKind.Relative), TestContext.Current.CancellationToken);
        info!.Product.Should().Be("Nabu");
        info.ApiVersion.Should().Be(1);
        info.ApiMinorVersion.Should().Be(6, "v1.0's additions (EXT-02, ADR 0064), the desktop recorder (ADR 0068), pages as guides (ADR 0074), version, screenshot undo and suggested crop additions (EDT-12, EDT-06, GEN-05), ADR 0080's and the trash (ADR 0084)");
    }

    [Fact]
    public async Task OpenApi_document_describes_the_api()
    {
        var json = await _client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);
        json.Should().Contain("/api/v1/server-info");
    }

    [Fact]
    public async Task Anonymous_api_calls_get_401_problem_details_without_learning_which_routes_exist()
    {
        // SEC-01: the API needs a signed-in caller, so an unknown route and a real one look the same.
        // Signed-in callers get 404 for unknown routes (SignInTests).
        var response = await _client.GetAsync(new Uri("/api/v1/does-not-exist", UriKind.Relative), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        response.Headers.Location.Should().BeNull("API callers are never redirected to the sign-in page");
    }

    private sealed record ServerInfoDto(string Product, string Version, int ApiVersion, int ApiMinorVersion);
}
