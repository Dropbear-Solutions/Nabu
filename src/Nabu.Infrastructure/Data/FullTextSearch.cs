using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Nabu.Infrastructure.Data;

/// <summary>
/// LIB-02: the full-text indexes behind library search (ADR 0014); since NFR-03 (ADR 0070) search asks the index on
/// <c>Guides.SearchText</c>, which holds every word of a guide, and (ADR 0080) the one on <c>PageSearchTexts</c>, which
/// holds every word of a page; COL-04 (ADR 0058, amended 2026-12-10) the ones on <c>GuidePublishedSearchTexts</c> and
/// <c>PagePublishedSearchTexts</c> hold the words of published versions. They are created after migrations, and only when
/// the SQL Server instance has Full-Text Search installed (the bundled image does); search falls back to simple
/// matching otherwise. They live outside the EF migrations because SQL Server refuses full-text DDL inside a
/// transaction, and because Full-Text Search can be installed on an existing server later: the next start creates
/// the indexes.
/// </summary>
public sealed class FullTextSearch(IOptions<DatabaseOptions> options, TimeProvider time, ILogger<FullTextSearch> logger)
{
    public const string CatalogName = "NabuSearch";

    /// <summary>How long a "not available" answer is trusted before the database is asked again.</summary>
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromMinutes(5);

    // LANGUAGE 0 (neutral): guides are written in many languages, and prefix matching does not need stemming.
    // STOPLIST OFF: every word is searchable, and a query made only of common words still finds something.
    private const string EnsureSql =
        $"""
        IF FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') = 1
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE [name] = N'{CatalogName}')
                EXEC (N'CREATE FULLTEXT CATALOG [{CatalogName}]');
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE [object_id] = OBJECT_ID(N'Guides'))
                EXEC (N'CREATE FULLTEXT INDEX ON [Guides] ([SearchText] LANGUAGE 0) KEY INDEX [PK_Guides] ON [{CatalogName}] WITH (CHANGE_TRACKING = AUTO, STOPLIST = OFF)');
            ELSE IF NOT EXISTS (SELECT 1 FROM sys.fulltext_index_columns WHERE [object_id] = OBJECT_ID(N'Guides') AND [column_id] = COLUMNPROPERTY(OBJECT_ID(N'Guides'), N'SearchText', 'ColumnId'))
            BEGIN
                -- NFR-03 (ADR 0070): an index made before v1.0 moves to the column holding all of a guide's words.
                EXEC (N'ALTER FULLTEXT INDEX ON [Guides] ADD ([SearchText] LANGUAGE 0)');
                EXEC (N'ALTER FULLTEXT INDEX ON [Guides] DROP ([Title], [DescriptionText])');
            END
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE [object_id] = OBJECT_ID(N'Steps'))
                EXEC (N'CREATE FULLTEXT INDEX ON [Steps] ([InstructionText] LANGUAGE 0) KEY INDEX [PK_Steps] ON [{CatalogName}] WITH (CHANGE_TRACKING = AUTO, STOPLIST = OFF)');
            -- LIB-02 (ADR 0080): every word of a page, as of a guide.
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE [object_id] = OBJECT_ID(N'{SearchTextTriggers.PageTable}'))
                EXEC (N'CREATE FULLTEXT INDEX ON [{SearchTextTriggers.PageTable}] ([SearchText] LANGUAGE 0) KEY INDEX [PK_{SearchTextTriggers.PageTable}] ON [{CatalogName}] WITH (CHANGE_TRACKING = AUTO, STOPLIST = OFF)');
            -- COL-04 (ADR 0058): the words of published versions, which readers in folders that require approvals search.
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE [object_id] = OBJECT_ID(N'{SearchTextTriggers.GuidePublishedTable}'))
                EXEC (N'CREATE FULLTEXT INDEX ON [{SearchTextTriggers.GuidePublishedTable}] ([SearchText] LANGUAGE 0) KEY INDEX [PK_{SearchTextTriggers.GuidePublishedTable}] ON [{CatalogName}] WITH (CHANGE_TRACKING = AUTO, STOPLIST = OFF)');
            IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE [object_id] = OBJECT_ID(N'{SearchTextTriggers.PagePublishedTable}'))
                EXEC (N'CREATE FULLTEXT INDEX ON [{SearchTextTriggers.PagePublishedTable}] ([SearchText] LANGUAGE 0) KEY INDEX [PK_{SearchTextTriggers.PagePublishedTable}] ON [{CatalogName}] WITH (CHANGE_TRACKING = AUTO, STOPLIST = OFF)');
        END
        """;

    private State? _state;

    /// <summary>
    /// Creates the catalog and indexes if Full-Text Search is installed and they are missing. Never throws for a
    /// missing feature or permission: search then falls back to simple matching and a warning is logged.
    /// </summary>
    public async Task EnsureIndexesAsync(NabuDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!options.Value.FullTextSearch)
        {
            return;
        }

        try
        {
            await db.Database.ExecuteSqlRawAsync(EnsureSql, cancellationToken);
        }
        catch (SqlException ex)
        {
            logger.LogWarning(ex, "Could not create the full-text indexes (error {Number}); library search will use simple matching.", ex.Number);
        }

        _state = null;
        if (!await IsAvailableAsync(db, cancellationToken))
        {
            logger.LogWarning(
                "SQL Server Full-Text Search is not installed, so library search uses simple matching, which is slower on "
                + "large libraries. The bundled database image includes it; see docs/adr/0014-library-search.md.");
        }
    }

    /// <summary>True when the full-text indexes exist and are enabled (checked again every few minutes while false).</summary>
    public async Task<bool> IsAvailableAsync(NabuDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!options.Value.FullTextSearch)
        {
            return false;
        }

        var now = time.GetUtcNow();
        if (_state is { } state && (state.Available || now - state.CheckedAt < RecheckInterval))
        {
            return state.Available;
        }

        bool available;
        try
        {
            var count = await db.Database.SqlQuery<int>(
                    $"""
                    SELECT COUNT(*) AS [Value] FROM sys.fulltext_indexes
                    WHERE [is_enabled] = 1 AND [object_id] IN (OBJECT_ID(N'Guides'), OBJECT_ID(N'Steps'), OBJECT_ID(N'PageSearchTexts'),
                        OBJECT_ID(N'GuidePublishedSearchTexts'), OBJECT_ID(N'PagePublishedSearchTexts'))
                    """)
                .SingleAsync(cancellationToken);
            available = count == 5;
        }
        catch (SqlException ex)
        {
            logger.LogWarning(ex, "Could not check for the full-text indexes (error {Number}).", ex.Number);
            available = false;
        }

        _state = new State(available, now);
        return available;
    }

    /// <summary>Called when a full-text query failed because the feature or an index is missing after all.</summary>
    public void MarkUnavailable(SqlException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        logger.LogWarning("A full-text search failed with error {Number}; using simple matching for a while.", error.Number);
        _state = new State(false, time.GetUtcNow());
    }

    /// <summary>Errors that mean "no full-text index here", as opposed to a real failure.</summary>
    public static bool IsUnavailableError(SqlException error) =>
        error is not null && error.Number is 7601 or 7609 or 7616;

    private sealed record State(bool Available, DateTimeOffset CheckedAt);
}
