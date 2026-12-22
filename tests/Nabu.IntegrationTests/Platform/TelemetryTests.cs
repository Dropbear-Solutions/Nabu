using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Nabu.IntegrationTests.Platform;

/// <summary>
/// DEP-10 (ADR 0053): with OpenTelemetry switched on, requests, SQL and Nabu's jobs become spans and metrics, logs are
/// exported with the trace they belong to, and a share link's token never leaves the server in a span (paths become
/// route templates). Off, nothing is collected.
/// </summary>
public sealed class TelemetryTests(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly List<Activity> _spans = [];
    private readonly List<Metric> _metrics = [];
    private readonly List<LogRecord> _logs = [];
    private NabuAppFactory _factory = null!;
    private TestBrowser _owner = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        _factory.Settings["Telemetry:Enabled"] = "true";

        // Port 9 (discard) on this machine: the OTLP exporters have nowhere to send to, which they put up with.
        _factory.Settings["Telemetry:OtlpEndpoint"] = "http://127.0.0.1:9";
        _factory.ServiceOverrides.Add(services => services
            .ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddInMemoryExporter(_spans))
            .ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddInMemoryExporter(_metrics))
            .ConfigureOpenTelemetryLoggerProvider(logging => logging.AddInMemoryExporter(_logs)));
        _owner = new TestBrowser(_factory);
        await _owner.SetupOwnerAsync(_factory);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Requests_and_jobs_are_traced_without_the_secrets_in_their_paths()
    {
        var guide = await _factory.CreateGuideAsync("owner@example.com", "Telemetry guide");
        var created = await _owner.SendJsonAsync(HttpMethod.Put, $"/api/v1/guides/{guide.Id}/link", new { access = "Anyone" });
        var url = new Uri((await created.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("url").GetString()!).PathAndQuery;
        using var visitor = new TestBrowser(_factory);
        (await visitor.GetAsync(url)).IsSuccessStatusCode.Should().BeTrue();
        await _factory.RunJobsAsync();
        Flush();

        // Copies: the exporters go on adding spans from work still running in the background (the outbox, analytics).
        // Tracing hears every server in this process, so share links that other tests open meanwhile are among them.
        var spans = _spans.ToArray();
        spans.Where(s => s.GetTagItem("http.route") as string == "s/{token}").Should().NotBeEmpty()
            .And.OnlyContain(s => s.GetTagItem("url.path") as string == "/s/{token}", "the token stays on the server");
        spans.Should().NotContain(s => (s.GetTagItem("url.path") as string ?? string.Empty).Contains(url.Split('/')[2], StringComparison.Ordinal));
        spans.Should().Contain(s => s.Source.Name == "Nabu" && s.DisplayName.StartsWith("job ", StringComparison.Ordinal) && s.GetTagItem("nabu.job.outcome") as string == "succeeded");
        _metrics.ToArray().Select(m => m.Name).Should().Contain("nabu.jobs.finished").And.Contain("http.server.request.duration");

        // Logs go out too, each with the trace of the request or job it was written in.
        var logs = _logs.ToArray();
        logs.Should().Contain(l => l.CategoryName != null && l.CategoryName.StartsWith("Nabu.", StringComparison.Ordinal));
        var traced = spans.Select(s => s.TraceId).ToHashSet();
        logs.Should().Contain(l => l.TraceId != default && traced.Contains(l.TraceId), "a log written while handling a request or job carries its trace");
    }

    private void Flush()
    {
        _factory.Services.GetRequiredService<TracerProvider>().ForceFlush();
        _factory.Services.GetRequiredService<MeterProvider>().ForceFlush();
        _factory.Services.GetRequiredService<LoggerProvider>().ForceFlush();
    }
}
