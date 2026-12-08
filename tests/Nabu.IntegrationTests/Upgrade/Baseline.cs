using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;
using Nabu.Core.Storage;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Upgrade;

/// <summary>
/// DEP-13 and ADR 0021: a database and blob store made by a released version of Nabu, with a manifest of what they
/// hold. The upgrade tests restore it, let the current code migrate it, and check that nothing was lost.
/// Files: <c>database.bak.gz</c> (a SQL Server backup), <c>blobs.zip</c> (the blob store's files as stored, encrypted)
/// and <c>manifest.json</c>.
/// </summary>
public sealed record BaselineManifest
{
    public required string Version { get; init; }

    /// <summary>The commit whose code made the baseline.</summary>
    public required string Commit { get; init; }

    public required DateTime CreatedUtc { get; init; }

    /// <summary>The migrations the baseline database had, in order.</summary>
    public required IReadOnlyList<string> Migrations { get; init; }

    public required string PublicBaseUrl { get; init; }

    /// <summary>The test-only storage encryption key the baseline was made with (Storage:Encryption:Key).</summary>
    public required string StorageKey { get; init; }

    /// <summary>The password of every local account in the baseline (test data only).</summary>
    public required string Password { get; init; }

    public required IReadOnlyList<BaselineUser> Users { get; init; }

    public required IReadOnlyList<BaselineWorkspace> Workspaces { get; init; }

    public required IReadOnlyList<BaselineInvitation> Invitations { get; init; }

    public required IReadOnlyList<BaselineGuide> Guides { get; init; }

    public required IReadOnlyList<BaselineShare> Shares { get; init; }

    public required IReadOnlyList<BaselineLink> Links { get; init; }

    /// <summary>What each person could do with each guide, as the baseline's own API answered.</summary>
    public required IReadOnlyList<BaselineAccess> Access { get; init; }

    public required IReadOnlyList<BaselineRecording> Recordings { get; init; }

    public required IReadOnlyList<BaselineExport> Exports { get; init; }

    /// <summary>SHA-256 (hex) of the decrypted content of every blob, by the key it had in the baseline.</summary>
    public required IReadOnlyDictionary<string, string> BlobSha256 { get; init; }

    /// <summary>Row counts of every table in the baseline database.</summary>
    public required IReadOnlyDictionary<string, long> TableRows { get; init; }
}

public sealed record BaselineUser(
    Guid Id,
    string Email,
    string DisplayName,
    string TimeZone,
    string Culture,
    bool HasPassword,
    string? AvatarKey,
    IReadOnlyList<string> Logins,
    IReadOnlyList<BaselineMembership> Memberships);

public sealed record BaselineMembership(Guid WorkspaceId, string Role);

public sealed record BaselineWorkspace(Guid Id, string Name, string? LogoKey, string DefaultLinkAccess, string? EntraTenantId);

public sealed record BaselineInvitation(Guid Id, Guid WorkspaceId, string Email, string Role, bool Accepted, bool Revoked);

public sealed record BaselineGuide(
    Guid Id,
    Guid WorkspaceId,
    Guid OwnerId,
    string Title,
    string DescriptionHtml,
    string Status,
    string? SourceDomain,
    bool Deleted,
    IReadOnlyList<BaselineStep> Steps);

public sealed record BaselineStep(
    Guid Id,
    int SortOrder,
    string ActionType,
    string InstructionHtml,
    string InstructionText,
    string? PageUrl,
    string? PageTitle,
    string? TypedValue,
    string? ImageKey,
    int? ImageWidth,
    int? ImageHeight,
    string? ViewJson,
    bool NeedsReview,
    bool Deleted);

public sealed record BaselineShare(Guid GuideId, Guid UserId, string Permission);

/// <summary>A share link; <see cref="Token"/> is the link's secret, kept so the test can open it (test data only).</summary>
public sealed record BaselineLink(Guid Id, Guid GuideId, string Access, bool Revoked, string Token);

/// <summary>The permission name the guide API reported, or <c>None</c> when it answered 404.</summary>
public sealed record BaselineAccess(string Email, Guid GuideId, string Permission);

public sealed record BaselineRecording(Guid Id, Guid UserId, string Status, Guid? GuideId, int Events);

public sealed record BaselineExport(Guid Id, Guid GuideId, Guid RequestedByUserId, string Format, string Status, string? BlobKey);

/// <summary>Reads, writes and restores baselines.</summary>
public static class Baseline
{
    public const string DatabaseFile = "database.bak.gz";
    public const string BlobsFile = "blobs.zip";
    public const string ManifestFile = "manifest.json";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The folder a baseline is copied to next to the test assembly.</summary>
    public static string Folder(string version) => Path.Combine(AppContext.BaseDirectory, "Upgrade", "Baselines", version);

    /// <summary>A test-only storage key derived from the version name, so a baseline can be made again identically.</summary>
    public static string StorageKeyFor(string version) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("nabu-upgrade-baseline-" + version)));

    public static BaselineManifest ReadManifest(string folder) =>
        JsonSerializer.Deserialize<BaselineManifest>(File.ReadAllText(Path.Combine(folder, ManifestFile)), Json)
        ?? throw new InvalidOperationException("The baseline manifest is empty.");

    public static async Task<string> Sha256Async(IBlobStore blobs, string key)
    {
        await using var stream = await blobs.OpenReadAsync(key, TestContext.Current.CancellationToken)
            ?? throw new InvalidOperationException($"The blob {key} is missing.");
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, TestContext.Current.CancellationToken));
    }

    /// <summary>Row counts of every user table in <paramref name="connectionString"/>'s database.</summary>
    public static async Task<Dictionary<string, long>> TableRowsAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.name, SUM(p.rows)
            FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
            WHERE t.is_ms_shipped = 0
            GROUP BY t.name
            """;
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            rows[reader.GetString(0)] = reader.GetInt64(1);
        }

        return rows;
    }

    /// <summary>Backs up <paramref name="database"/> and returns the backup, gzip-compressed.</summary>
    public static async Task<byte[]> BackupAsync(SqlServerFixture sql, string database)
    {
        var path = $"/tmp/{database}.bak";
        await ExecuteAsync(sql.ConnectionStringFor("master"), $"BACKUP DATABASE [{database}] TO DISK = N'{path}' WITH INIT, FORMAT, COPY_ONLY, CHECKSUM");
        var backup = await sql.ReadFromContainerAsync(path);
        using var compressed = new MemoryStream();
        await using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            await gzip.WriteAsync(backup, TestContext.Current.CancellationToken);
        }

        return compressed.ToArray();
    }

    /// <summary>Restores a baseline's database as a new database on the test server; returns its connection string.</summary>
    public static async Task<string> RestoreAsync(SqlServerFixture sql, string folder)
    {
        byte[] backup;
        await using (var gzip = new GZipStream(File.OpenRead(Path.Combine(folder, DatabaseFile)), CompressionMode.Decompress))
        {
            using var plain = new MemoryStream();
            await gzip.CopyToAsync(plain, TestContext.Current.CancellationToken);
            backup = plain.ToArray();
        }

        var database = SqlServerFixture.NewDatabaseName();
        var path = $"/tmp/{database}.bak";
        await sql.CopyToContainerAsync(backup, path);

        var moves = new List<string>();
        await using (var connection = new SqlConnection(sql.ConnectionStringFor("master")))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = $"RESTORE FILELISTONLY FROM DISK = N'{path}'";
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            var index = 0;
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                var logical = reader.GetString(reader.GetOrdinal("LogicalName"));
                var type = reader.GetString(reader.GetOrdinal("Type"));
                var file = type switch
                {
                    "L" => $"/var/opt/mssql/data/{database}_log.ldf",
                    "D" when index == 0 => $"/var/opt/mssql/data/{database}.mdf",
                    _ => $"/var/opt/mssql/data/{database}_{index}",
                };
                moves.Add($"MOVE N'{logical.Replace("'", "''", StringComparison.Ordinal)}' TO N'{file}'");
                index++;
            }
        }

        await ExecuteAsync(sql.ConnectionStringFor("master"), $"RESTORE DATABASE [{database}] FROM DISK = N'{path}' WITH {string.Join(", ", moves)}, RECOVERY");
        return sql.ConnectionStringFor(database);
    }

    /// <summary>Unpacks the baseline's blob files into <paramref name="root"/> (the store of the app under test).</summary>
    public static void ExtractBlobs(string folder, string root)
    {
        Directory.CreateDirectory(root);
        ZipFile.ExtractToDirectory(Path.Combine(folder, BlobsFile), root, overwriteFiles: true);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
