namespace Nabu.Infrastructure.Data;

/// <summary>DEP-05: database behaviour at startup.</summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>Apply pending migrations when the app starts (default). Set to false and run <c>--migrate-only</c> instead.</summary>
    public bool AutoMigrate { get; set; } = true;

    /// <summary>How long startup keeps retrying while SQL Server is still starting.</summary>
    public TimeSpan StartupConnectTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// LIB-02: search the library with SQL Server Full-Text Search when it is installed (default). When it is not
    /// installed, or this is false, search falls back to simple matching, which is slower on large libraries.
    /// </summary>
    public bool FullTextSearch { get; set; } = true;
}
