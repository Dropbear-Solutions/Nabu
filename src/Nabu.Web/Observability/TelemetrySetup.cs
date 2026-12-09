using System.Diagnostics;
using Nabu.Infrastructure.Observability;
using Nabu.Web.Endpoints;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Nabu.Web.Observability;

/// <summary>DEP-10 (ADR 0053): section <c>OpenTelemetry</c>. Off by default: nothing leaves the server unless it is switched on.</summary>
public sealed class TelemetryOptions
{
    public const string SectionName = "OpenTelemetry";

    /// <summary>
    /// Exports traces, metrics and logs with OTLP, to the collector the standard <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>
    /// variable names (<c>http://localhost:4317</c> by default).
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>The <c>service.name</c> the telemetry carries, to tell several Nabu servers apart.</summary>
    public string ServiceName { get; set; } = "nabu";
}

/// <summary>
/// DEP-10 (ADR 0053): OpenTelemetry for the web host: requests, outgoing HTTP calls, SQL Server, the .NET runtime, and
/// Nabu's own jobs, OCR and generation (<see cref="NabuTelemetry"/>). No request path leaves with a secret in it: the
/// route template replaces the path (a share link's token, an invitation's code), query strings are dropped, and SQL
/// is recorded without its text.
/// </summary>
internal static class TelemetrySetup
{
    public static WebApplicationBuilder AddNabuTelemetry(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(TelemetryOptions.SectionName).Get<TelemetryOptions>() ?? new TelemetryOptions();
        if (!options.Enabled)
        {
            return builder;
        }

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(options.ServiceName, serviceVersion: AppVersion.Current))
            .WithTracing(tracing => tracing
                .AddSource(NabuTelemetry.Name)
                .AddAspNetCoreInstrumentation(aspNet =>
                {
                    aspNet.RecordException = true;
                    aspNet.Filter = context => !context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase);
                })
                // EXT-03 (ADR 0065): a webhook's address can hold a secret of its receiver's, so its calls are not traced.
                // NFR-09 (Q14): nor are breached password look-ups, whose address holds the start of a password's hash.
                .AddHttpClientInstrumentation(http => http.FilterHttpRequestMessage = request =>
                    !(request.Options.TryGetValue(Nabu.Infrastructure.Webhooks.WebhookSender.WebhookRequest, out var webhook) && webhook)
                    && !(request.Options.TryGetValue(Nabu.Infrastructure.Identity.BreachedPasswordChecker.PasswordCheckRequest, out var passwordCheck) && passwordCheck))
                .AddSqlClientInstrumentation()
                .AddProcessor(new NoSecretsInPaths())
                .AddOtlpExporter())
            .WithMetrics(metrics => metrics
                .AddMeter(NabuTelemetry.Name)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddOtlpExporter())
            .WithLogging(logging => logging.AddOtlpExporter());
        return builder;
    }
}

/// <summary>
/// DEP-10: before a request's span leaves, its path becomes its route template (<c>/s/{token}</c>), and its query and
/// full URL go: paths and queries carry share-link tokens, invitation codes and media signatures.
/// </summary>
internal sealed class NoSecretsInPaths : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.GetTagItem("url.path") is null && data.GetTagItem("url.full") is null)
        {
            return;
        }

        // Razor Pages report their route without the leading slash (s/{token}); the path keeps the shape of a path.
        var route = data.GetTagItem("http.route") as string;
        data.SetTag("url.path", route is null ? "/{path}" : route.StartsWith('/') ? route : "/" + route);
        data.SetTag("url.query", null);
        data.SetTag("url.full", null);
    }
}
