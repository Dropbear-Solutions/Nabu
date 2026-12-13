using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace Nabu.Infrastructure.Observability;

/// <summary>
/// DEP-10 (ADR 0053): Nabu's own traces and metrics, with .NET's built-in types so no layer depends on OpenTelemetry;
/// the web host exports them with OpenTelemetry when it is switched on. Nothing here names a person or holds content:
/// spans and measurements carry job types, outcomes and durations only.
/// </summary>
public static class NabuTelemetry
{
    public const string Name = "Nabu";

    private static readonly string Version =
        typeof(NabuTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static ActivitySource Source { get; } = new(Name, Version);

    public static Meter Meter { get; } = new(Name, Version);

    /// <summary>Background jobs finished, by <c>nabu.job.type</c> and <c>nabu.job.outcome</c> (succeeded, retried, failed).</summary>
    public static Counter<long> JobsFinished { get; } = Meter.CreateCounter<long>("nabu.jobs.finished", unit: "{job}", description: "Background jobs that finished an attempt.");

    /// <summary>How long a job's attempt took, by type.</summary>
    public static Histogram<double> JobDuration { get; } = Meter.CreateHistogram<double>("nabu.jobs.duration", unit: "s", description: "How long a background job's attempt took.");

    /// <summary>PRV-10: how long reading one screenshot with OCR took.</summary>
    public static Histogram<double> OcrDuration { get; } = Meter.CreateHistogram<double>("nabu.ocr.duration", unit: "s", description: "How long OCR of one screenshot took.");

    /// <summary>Guides made from recordings.</summary>
    public static Counter<long> GuidesGenerated { get; } = Meter.CreateCounter<long>("nabu.guides.generated", unit: "{guide}", description: "Guides made from recordings.");

    /// <summary>EXP-10: guides imported from another tool's export, by <c>nabu.import.format</c> (pdf or word).</summary>
    public static Counter<long> GuidesImported { get; } = Meter.CreateCounter<long>("nabu.guides.imported", unit: "{guide}", description: "Guides imported from another tool's export.");
}
