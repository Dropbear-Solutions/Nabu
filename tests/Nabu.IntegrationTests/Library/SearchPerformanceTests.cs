using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Permissions;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Library;

/// <summary>
/// NFR-03 (ADR 0070): with 100,000 guides in a workspace, the library answers a search in under 500 ms, for an Owner
/// and for an Editor who sees only part of the workspace (Restricted folders, one of them granted); so do its first
/// page, a page deep into it, and the library page itself. The guides are copied in SQL from one made the usual way, so
/// every column is as the app writes it, with words spread so that a search matches every guide, about 2,700 of them
/// or about a hundred. Run alone (<c>--filter Category=Performance</c>); seeding and indexing take several minutes.
/// With NABU_TEST_SQL_SERVER set to a running server, NABU_PERF_DATABASE names a database to seed once and reuse.
/// </summary>
[Trait("Category", "Performance")]
public sealed class SearchPerformanceTests(SqlServerFixture sql) : IAsyncLifetime
{
    private static readonly string? ReusedDatabase = Environment.GetEnvironmentVariable("NABU_PERF_DATABASE");

    private const int GuideCount = 100_000;
    private const int StepsPerGuide = 3;
    private const int FolderCount = 10;
    private const string Owner = "olive@example.com";
    private const string Editor = "ed@example.com";
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(500);

    private readonly NabuAppFactory _factory = new(string.IsNullOrWhiteSpace(ReusedDatabase) ? sql.NewDatabaseConnectionString() : sql.ConnectionStringFor(ReusedDatabase))
    {
        CaptureEmail = true,
        Settings = { ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Information" },
    };
    private readonly Dictionary<string, TestBrowser> _browsers = [];
    private string _library = string.Empty;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var owner = new TestBrowser(_factory);
        if (await SeededAlreadyAsync())
        {
            (await owner.SignInAsync(Owner)).StatusCode.Should().Be(HttpStatusCode.Redirect);
            _browsers[Owner] = owner;
            var editor = new TestBrowser(_factory);
            (await editor.SignInAsync(Editor)).StatusCode.Should().Be(HttpStatusCode.Redirect);
            _browsers[Editor] = editor;
        }
        else
        {
            await owner.SetupOwnerAsync(_factory, Owner, "Acme");
            _browsers[Owner] = owner;
            _browsers[Editor] = await owner.AddMemberAsync(_factory, Editor, WorkspaceRole.Editor);
            await SeedAsync();
        }

        var home = await owner.GetAsync("/");
        _library = TestBrowser.Location(home).Split('?')[0].TrimEnd('/');

        // Also when the database is reused: an upgrade at start-up may have the indexes populated again.
        await using var connection = new SqlConnection(_factory.ConnectionString);
        await connection.OpenAsync(Ct);
        await WaitForFullTextAsync(connection);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task The_library_answers_in_under_half_a_second_with_100000_guides()
    {
        (string What, string Url)[] requests =
        [
            ("first page", "/api/v1/guides?pageSize=24"),
            ("page 2,000", "/api/v1/guides?pageSize=24&page=2000"),
            ("by name", "/api/v1/guides?pageSize=24&sort=name"),
            ("a word in every guide", "/api/v1/guides?pageSize=24&q=click"),
            ("a word in ~2,700 guides", $"/api/v1/guides?pageSize=24&q={Word(5)}"),
            ("a word in ~100 guides", $"/api/v1/guides?pageSize=24&q={Word(420)}"),
            ("two words", $"/api/v1/guides?pageSize=24&q=click+{Word(5)}"),
            ("the start of a word", $"/api/v1/guides?pageSize=24&q={Word(420)[..4]}"),
            ("the library page", _library),
            ("the library page, searching", $"{_library}?q={Word(5)}"),
        ];

        if (Environment.GetEnvironmentVariable("NABU_PERF_TRACE") is { Length: > 0 } trace)
        {
            // Diagnostics: the database commands of each request, with their times, written to the named file.
            var lines = new StringBuilder();
            foreach (var (what, url) in requests)
            {
                await MeasureAsync(_browsers[Editor], url);
                var before = _factory.Logs.Lines.Count;
                var stopwatch = Stopwatch.StartNew();
                (await _browsers[Editor].GetAsync(url)).Dispose();
                lines.AppendLine(CultureInfo.InvariantCulture, $"== {what}: {stopwatch.ElapsedMilliseconds} ms");
                foreach (var line in _factory.Logs.Lines.Skip(before).Where(l => l.Contains("Executed DbCommand", StringComparison.Ordinal)))
                {
                    lines.AppendLine("   " + line.ReplaceLineEndings(" ")[..Math.Min(260, line.Length)]);
                }
            }

            await File.WriteAllTextAsync(trace, lines.ToString(), Ct);
        }

        var report = new StringBuilder();
        var slow = new List<string>();
        foreach (var person in new[] { Owner, Editor })
        {
            var browser = _browsers[person];
            foreach (var (what, url) in requests)
            {
                var (median, total) = await MeasureAsync(browser, url);
                var line = string.Create(CultureInfo.InvariantCulture, $"{(person == Owner ? "Owner" : "Editor"),-6} {what,-28} {median.TotalMilliseconds,6:F0} ms  ({total} guides)");
                report.AppendLine(line);
                if (median >= Limit)
                {
                    slow.Add(line);
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine("NFR-03, the median of five runs after one to warm up:\n" + report);
        slow.Should().BeEmpty($"every request must answer in under {Limit.TotalMilliseconds} ms:\n{report}");
    }

    /// <summary>The median time of five requests, after one to warm up, and how many guides the answer counts.</summary>
    private async Task<(TimeSpan Median, string Total)> MeasureAsync(TestBrowser browser, string url)
    {
        var total = await TotalAsync(browser, url);
        var times = new List<TimeSpan>();
        for (var i = 0; i < 5; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            using var response = await browser.GetAsync(url);
            await response.Content.ReadAsByteArrayAsync(Ct);
            stopwatch.Stop();
            response.StatusCode.Should().Be(HttpStatusCode.OK, url);
            times.Add(stopwatch.Elapsed);
        }

        times.Sort();
        return (times[2], total);
    }

    private async Task<string> TotalAsync(TestBrowser browser, string url)
    {
        using var response = await browser.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, url + "\n" + string.Join("\n", _factory.Logs.Lines.Where(l => l.StartsWith("Error", StringComparison.Ordinal) || l.StartsWith("Critical", StringComparison.Ordinal)).TakeLast(3)));
        if (!url.StartsWith("/api/", StringComparison.Ordinal))
        {
            return "page";
        }

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        return body.TryGetProperty("total", out var total) ? total.ToString() : body.GetProperty("items").GetArrayLength().ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Whether the reused database (NABU_PERF_DATABASE) holds the guides already.</summary>
    private async Task<bool> SeededAlreadyAsync()
    {
        if (string.IsNullOrWhiteSpace(ReusedDatabase))
        {
            return false;
        }

        await using var connection = new SqlConnection(sql.ConnectionStringFor("master"));
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(
            $"IF DB_ID(@name) IS NULL SELECT 0 ELSE EXEC (N'SELECT COUNT_BIG(*) FROM [' + @name + N'].[dbo].[Guides]')", connection);
        command.Parameters.AddWithValue("@name", ReusedDatabase);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture) >= GuideCount;
    }

    /// <summary>
    /// Ten folders (five Restricted, the Editor given View on one of them), one guide made the usual way, then 100,000
    /// copies of it and its steps in SQL, spread over the folders, with their own words and dates.
    /// </summary>
    private async Task SeedAsync()
    {
        var ownerId = await _factory.UserIdAsync(Owner);
        var editorId = await _factory.UserIdAsync(Editor);
        var workspaceId = await _factory.WorkspaceIdAsync("Acme");
        var folders = new List<Guid>();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var commands = scope.ServiceProvider.GetRequiredService<FolderCommands>();
            for (var f = 0; f < FolderCount; f++)
            {
                var created = await commands.CreateAsync(workspaceId, ownerId, WorkspaceRole.Owner, parentId: null, $"Team {f}", Ct);
                folders.Add(created.FolderId!.Value);
                if (f >= FolderCount / 2)
                {
                    (await commands.SetRestrictedAsync(ownerId, created.FolderId.Value, restricted: true, Ct)).Outcome.Should().Be(LibraryOutcome.Done);
                }
            }

            var grants = scope.ServiceProvider.GetRequiredService<GrantService>();
            (await grants.SetAsync(ownerId, new ItemRef(ItemType.Folder, folders[FolderCount / 2]), PrincipalType.User, editorId, AccessLevel.View, Ct))
                .Outcome.Should().Be(LibraryOutcome.Done);
        }

        var template = await _factory.CreateTextGuideAsync(Owner, "Template", "Template", ["Template 1", "Template 2", "Template 3"]);
        await using var connection = new SqlConnection(_factory.ConnectionString);
        await connection.OpenAsync(Ct);
        await ExecuteAsync(connection, Numbers());
        await ExecuteAsync(connection, Vocabulary());
        await ExecuteAsync(connection, Folders(folders));

        var guideColumns = await ColumnsAsync(connection, "Guides");
        var guideValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = "n.Id",
            ["FolderId"] = "f.Id",
            ["Title"] = "CONCAT(N'How to ', t1.w, N' the ', t2.w, N' ', n.i)",
            ["DescriptionText"] = "CONCAT(N'Covers the ', d.w, N' process.')",
            ["DescriptionHtml"] = "CONCAT(N'<p>Covers the ', d.w, N' process.</p>')",
            ["SourceDomain"] = "CONCAT(N'app', n.i % 50, N'.example.com')",
            // GuideStatus: Archived (3) for one in twenty, which the library leaves out; Draft (0) and Published (1).
            ["Status"] = "CASE WHEN n.i % 20 = 0 THEN 3 WHEN n.i % 3 = 0 THEN 0 ELSE 1 END",
            ["CreatedUtc"] = "DATEADD(MINUTE, -2 * n.i, SYSUTCDATETIME())",
            ["UpdatedUtc"] = "DATEADD(MINUTE, -n.i, SYSUTCDATETIME())",
        };
        await ExecuteAsync(connection, $"""
            INSERT INTO [Guides] ({string.Join(", ", guideColumns.Select(c => $"[{c}]"))})
            SELECT {string.Join(", ", guideColumns.Select(c => guideValues.GetValueOrDefault(c) ?? $"g.[{c}]"))}
            FROM #n n
            JOIN #f f ON f.k = n.i % {FolderCount}
            JOIN #v t1 ON t1.k = (n.i * 7) % 1000
            JOIN #v t2 ON t2.k = (n.i * 13 + 1) % 1000
            JOIN #v d ON d.k = n.i % 37
            CROSS JOIN [Guides] g
            WHERE g.[Id] = '{template}'
            """);

        var stepColumns = await ColumnsAsync(connection, "Steps");
        var stepValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = "NEWID()",
            ["GuideId"] = "n.Id",
            ["InstructionText"] = "CONCAT(N'Click the ', w.w, N' button')",
            ["InstructionHtml"] = "CONCAT(N'<p>Click the <strong>', w.w, N'</strong> button</p>')",
            ["CreatedUtc"] = "DATEADD(MINUTE, -2 * n.i, SYSUTCDATETIME())",
            ["UpdatedUtc"] = "DATEADD(MINUTE, -n.i, SYSUTCDATETIME())",
        };
        await ExecuteAsync(connection, $"""
            INSERT INTO [Steps] ({string.Join(", ", stepColumns.Select(c => $"[{c}]"))})
            SELECT {string.Join(", ", stepColumns.Select(c => stepValues.GetValueOrDefault(c) ?? $"s.[{c}]"))}
            FROM #n n
            CROSS JOIN [Steps] s
            JOIN #v w ON w.k = (n.i + s.[SortOrder] * 101 + 500) % 1000
            WHERE s.[GuideId] = '{template}'
            """);
        await ExecuteAsync(connection, $"DELETE FROM [Steps] WHERE [GuideId] = '{template}'; DELETE FROM [Guides] WHERE [Id] = '{template}';");
        await ExecuteAsync(connection, "UPDATE STATISTICS [Guides]; UPDATE STATISTICS [Steps];");
    }

    private static string Numbers() => $"""
        CREATE TABLE #n (i int NOT NULL PRIMARY KEY, Id uniqueidentifier NOT NULL);
        INSERT INTO #n (i, Id)
        SELECT TOP ({GuideCount}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), NEWID()
        FROM sys.all_objects a CROSS JOIN sys.all_objects b;
        """;

    private static string Vocabulary()
    {
        var values = string.Join(", ", Enumerable.Range(0, 1000).Select(k => $"({k}, N'{Word(k)}')"));
        return $"CREATE TABLE #v (k int NOT NULL PRIMARY KEY, w nvarchar(40) NOT NULL); INSERT INTO #v (k, w) VALUES {values};";
    }

    private static string Folders(List<Guid> folders)
    {
        var values = string.Join(", ", folders.Select((id, k) => $"({k}, '{id}')"));
        return $"CREATE TABLE #f (k int NOT NULL PRIMARY KEY, Id uniqueidentifier NOT NULL); INSERT INTO #f (k, Id) VALUES {values};";
    }

    /// <summary>A made-up word, the same for the same number: one of 1,000, none a prefix of another.</summary>
    private static string Word(int k)
    {
        string[] first = ["bra", "cle", "dro", "fen", "gla", "hov", "jir", "kle", "lom", "mur"];
        string[] second = ["ban", "cet", "dil", "fom", "gur", "hex", "jat", "kov", "lin", "mup"];
        string[] third = ["dor", "fax", "gim", "hul", "jon", "kip", "lur", "mex", "nop", "quz"];
        return first[k / 100] + second[k / 10 % 10] + third[k % 10];
    }

    /// <summary>The columns of a table the app writes (not computed, not row versions).</summary>
    private static async Task<List<string>> ColumnsAsync(SqlConnection connection, string table)
    {
        await using var command = new SqlCommand(
            "SELECT [name] FROM sys.columns WHERE [object_id] = OBJECT_ID(@table) AND is_computed = 0 AND is_identity = 0 AND system_type_id <> 189 ORDER BY column_id",
            connection);
        command.Parameters.AddWithValue("@table", table);
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Full-Text Search indexes the new rows in the background; the measurements wait until it has.</summary>
    private static async Task WaitForFullTextAsync(SqlConnection connection)
    {
        var deadline = DateTime.UtcNow.AddMinutes(15);
        while (true)
        {
            await using var command = new SqlCommand(
                $"""
                SELECT CAST(OBJECTPROPERTYEX(OBJECT_ID(N'Guides'), 'TableFulltextPendingChanges') AS int)
                     + CAST(OBJECTPROPERTYEX(OBJECT_ID(N'Steps'), 'TableFulltextPendingChanges') AS int)
                     + CAST(OBJECTPROPERTYEX(OBJECT_ID(N'Guides'), 'TableFulltextPopulateStatus') AS int)
                     + CAST(OBJECTPROPERTYEX(OBJECT_ID(N'Steps'), 'TableFulltextPopulateStatus') AS int)
                     + CAST(FULLTEXTCATALOGPROPERTY(N'{FullTextSearch.CatalogName}', 'PopulateStatus') AS int)
                """,
                connection);
            if ((int)(await command.ExecuteScalarAsync(Ct))! == 0)
            {
                return;
            }

            DateTime.UtcNow.Should().BeBefore(deadline, "Full-Text Search should index 400,000 rows in a few minutes");
            await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        }
    }
}
