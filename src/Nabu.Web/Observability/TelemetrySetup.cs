using System.Diagnostics;
using Nabu.Infrastructure.Observability;
using Nabu.Web.Endpoints;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Nabu.Web.Observability;

/// <summary>
/// DEP-10 (ADR 0053): section <c>Telemetry</c>. Off by default: nothing leaves the server unless it is switched on.
/// Servers set up before v1 may still use the old section name <c>OpenTelemetry</c>; while one of its settings is set it
/// is used instead, and the server warns at start-up.
/// </summary>
public sealed class TelemetryOptions
{
    public const string SectionName = "Telemetry";

    /// <summary>The section's name before v1.</summary>
    public const string OldSectionName = "OpenTelemetry";

    /// <summary>The standard variable that names the OTLP collector, read when <see cref="OtlpEndpoint"/> is empty.</summary>
    public const string StandardEndpointVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>Exports traces, metrics and logs with OTLP, to <see cref="OtlpEndpoint"/>.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The OTLP collector, such as <c>http://collector:4317</c>. Empty: the one the standard
    /// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> variable names, or <c>http://localhost:4317</c>.
    /// </summary>
    public string OtlpEndpoint { get; set; } = string.Empty;

    /// <summary>The <c>service.name</c> the telemetry carries, to tell several Nabu servers apart.</summary>
    public string ServiceName { get; set; } = "nabu";

    /// <summary>The settings, with those under the old section name used while they are set.</summary>
    public static TelemetryOptions Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.GetSection(SectionName).Get<TelemetryOptions>() ?? new TelemetryOptions();
        var old = configuration.GetSection(OldSectionName);
        if (!string.IsNullOrWhiteSpace(old[nameof(Enabled)]))
        {
            options.Enabled = old.GetValue<bool>(nameof(Enabled));
        }

        if (!string.IsNullOrWhiteSpace(old[nameof(ServiceName)]))
        {
            options.ServiceName = old[nameof(ServiceName)]!;
        }

        if (!string.IsNullOrWhiteSpace(options.OtlpEndpoint)
            && (!Uri.TryCreate(options.OtlpEndpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https")))
        {
            throw new InvalidOperationException(
                $"Telemetry:OtlpEndpoint \"{options.OtlpEndpoint}\" is not an http:// or https:// address, such as http://collector:4317.");
        }

        return options;
    }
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
        var options = TelemetryOptions.Read(builder.Configuration);
        if (!options.Enabled)
        {
            return builder;
        }

        // The exporters read the standard variable from the configuration, which also adds the signal's path
        // (/v1/traces...) when the protocol is http/protobuf; Telemetry:OtlpEndpoint, when set, takes its place.
        if (!string.IsNullOrWhiteSpace(options.OtlpEndpoint))
        {
            builder.Configuration.AddInMemoryCollection([new(TelemetryOptions.StandardEndpointVariable, options.OtlpEndpoint)]);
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
