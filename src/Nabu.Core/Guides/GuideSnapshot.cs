using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nabu.Core.Guides;

/// <summary>
/// EDT-12 (ADR 0057): a guide as a version keeps it: the vocabulary of the open guide format (EXP-09), with what editing
/// needs and readers do not: the stored image of each step with its layers, and the rows' ids, so a restore puts each
/// row back where it was, comments and all.
/// </summary>
public sealed record GuideSnapshot(string Title, string DescriptionHtml, IReadOnlyList<SnapshotRow> Rows)
{
    public const string FormatName = "nabu.version";

    public const int CurrentSchema = 1;

    public string Format { get; init; } = FormatName;

    public int Schema { get; init; } = CurrentSchema;

    /// <summary>The description as plain text, for comparing versions.</summary>
    public string DescriptionText { get; init; } = string.Empty;

    /// <summary>The number of steps (headings and callouts are not steps).</summary>
    [JsonIgnore]
    public int StepCount => Rows.Count(r => r.Kind == StepKind.Step);
}

/// <summary>One row of a <see cref="GuideSnapshot"/>: a step, a section heading or a callout.</summary>
public sealed record SnapshotRow(
    Guid Id,
    StepKind Kind,
    StepActionType Action,
    string InstructionHtml,
    string InstructionText,
    CalloutStyle? CalloutStyle = null,
    string? PageUrl = null,
    string? PageTitle = null,
    string? TypedValue = null,
    string? TargetJson = null,
    SnapshotImage? Image = null,
    bool NeedsReview = false)
{
    /// <summary>
    /// EDT-11 (ADR 0077): where the row was copied from; left out for other rows, so versions kept before it was added
    /// read the same (their rows were never copied).
    /// </summary>
    public StepSource? CopiedFrom { get; init; }
}

/// <summary>
/// A step's stored screenshot in a version, with its layers (<see cref="StepView"/> JSON) and where it stood in the
/// redaction review (PRV-07). Originals are never in a version: they follow the workspace's originals policy.
/// </summary>
public sealed record SnapshotImage(string Key, int Width, int Height, string? ViewJson, DateTime? FlattenedUtc, DateTime? FlattenDueUtc);

/// <summary>EDT-12: how snapshots are written and read: compact JSON, then gzip; the hash is of the JSON.</summary>
public static class GuideSnapshots
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        MaxDepth = 16,
    };

    public static (byte[] Compressed, byte[] Hash) Write(GuideSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var json = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(json);
        }

        return (buffer.ToArray(), SHA256.HashData(json));
    }

    public static GuideSnapshot Read(byte[] compressed)
    {
        ArgumentNullException.ThrowIfNull(compressed);
        using var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        var snapshot = JsonSerializer.Deserialize<GuideSnapshot>(gzip, Json) ?? throw new InvalidDataException("The version is empty.");
        return snapshot.Format == GuideSnapshot.FormatName && snapshot.Schema <= GuideSnapshot.CurrentSchema
            ? snapshot
            : throw new InvalidDataException("The version was written in a format this server does not know.");
    }
}
