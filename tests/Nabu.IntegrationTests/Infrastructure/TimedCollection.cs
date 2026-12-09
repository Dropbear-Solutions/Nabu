namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>
/// Tests that time something against a requirement (NFR-05) run in this collection: on their own, after the tests
/// that run in parallel have finished, so the time measured is Nabu's and not that of other tests sharing the CPU.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimedCollection
{
    public const string Name = "Timed against a requirement";
}
