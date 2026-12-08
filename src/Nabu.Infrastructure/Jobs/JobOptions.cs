namespace Nabu.Infrastructure.Jobs;

/// <summary>Background job worker settings.</summary>
public sealed class JobOptions
{
    public const string SectionName = "Jobs";

    /// <summary>Run the worker in this process (default). Tests turn it off and process jobs explicitly.</summary>
    public bool WorkerEnabled { get; set; } = true;

    /// <summary>How many jobs this process works on at once.</summary>
    public int WorkerCount { get; set; } = 2;

    /// <summary>How often an idle worker polls the queue table.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a worker owns a claimed job. If the process dies, another worker reclaims it after this.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Succeeded jobs are deleted after this long.</summary>
    public TimeSpan RetainSucceededFor { get; set; } = TimeSpan.FromDays(7);
}
