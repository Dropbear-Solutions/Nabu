using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Jobs;

namespace Nabu.Infrastructure.Jobs;

/// <summary>Maps stored job type names to payload types and handlers.</summary>
public sealed class JobHandlerRegistry
{
    private readonly Dictionary<string, JobRegistration> _registrations = new(StringComparer.Ordinal);

    public void Register<TPayload, THandler>()
        where TPayload : IJobPayload
        where THandler : class, IJobHandler<TPayload>
    {
        _registrations[TPayload.JobType] = new JobRegistration(
            TPayload.JobType,
            TPayload.IsSensitive,
            async (services, json, context, cancellationToken) =>
            {
                var payload = JsonSerializer.Deserialize<TPayload>(json, JobSerializer.Options)
                    ?? throw new InvalidOperationException($"Job {context.JobId} has an empty payload.");
                var handler = services.GetRequiredService<THandler>();
                await handler.HandleAsync(payload, context, cancellationToken);
            });
    }

    public bool TryGet(string type, out JobRegistration registration) =>
        _registrations.TryGetValue(type, out registration!);
}

public sealed record JobRegistration(
    string Type,
    bool IsSensitive,
    Func<IServiceProvider, string, JobContext, CancellationToken, Task> Invoke);

internal static class JobSerializer
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}

public static class JobServiceCollectionExtensions
{
    /// <summary>
    /// NFR-08: gives a job type <paramref name="workers"/> workers of its own in each process, which run nothing else,
    /// while the other workers leave it alone: slow work of that type (a webhook's receiver that does not answer, ADR
    /// 0065) cannot hold up email, exports or the outbox.
    /// </summary>
    public static IServiceCollection AddJobLane(this IServiceCollection services, string jobType, int workers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        services.AddSingleton(new JobLane(jobType, Math.Clamp(workers, 1, 16)));
        return services;
    }

    /// <summary>Registers a job handler. Handlers are resolved from a fresh scope for every job.</summary>
    public static IServiceCollection AddJobHandler<TPayload, THandler>(this IServiceCollection services)
        where TPayload : IJobPayload
        where THandler : class, IJobHandler<TPayload>
    {
        services.AddScoped<THandler>();
        services.AddSingleton<Action<JobHandlerRegistry>>(registry => registry.Register<TPayload, THandler>());
        return services;
    }
}

/// <summary>A job type with workers of its own (<see cref="JobServiceCollectionExtensions.AddJobLane"/>).</summary>
public sealed record JobLane(string JobType, int Workers);

/// <summary>Which job types a worker takes: all, only one, or all but some.</summary>
public sealed record JobFilter(string? Only, IReadOnlyList<string> Except)
{
    public static JobFilter All { get; } = new(null, []);

    public static JobFilter OnlyType(string jobType) => new(jobType, []);

    public static JobFilter AllBut(IReadOnlyList<string> jobTypes) => new(null, jobTypes);
}
