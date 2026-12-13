using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// EXP-09: the open Nabu guide format, documented in <c>docs/guide-format.md</c>: a zip with <c>guide.json</c> and the
/// step images in <c>images/</c>. Images are the flattened ones (PRV-02): blurred regions cannot be recovered from
/// the file, and the editing layers are not included. GEN-06 (ADR 0033): a guide with section headings or callouts
/// (EDT-07) is written as schema version 2, where every entry of <c>steps</c> has a <c>kind</c>; a guide with only steps
/// is still version 1, so readers of version 1 keep reading it. A copied row (EDT-11) says where it came from, in a
/// property readers may ignore, so the version does not change for it.
/// </summary>
internal sealed class NativeGuideExporter : IGuideExporter
{
    public const string ManifestName = "guide.json";

    public const string FormatName = "nabu.guide";

    /// <summary>The version of a guide without section headings: the v0.1 format, unchanged.</summary>
    public const int SchemaVersion = 1;

    /// <summary>GEN-06 and EDT-07: the version of a guide with section headings or callouts (D11 in the v1 plan).</summary>
    public const int SectionsSchemaVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string Generator = "Nabu " +
        (typeof(NativeGuideExporter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0");

    public ExportFormat Format => ExportFormat.Native;

    public async Task WriteAsync(ExportDocument guide, Stream output, ExportProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken);
        await ZipExport.AddTextAsync(zip, ManifestName, Serialize(guide), guide.ExportedUtc, cancellationToken);
        await progress.ReportAsync(10, cancellationToken);
        await ZipExport.AddImagesAsync(zip, guide, progress.Part(10, 100), cancellationToken);
    }

    /// <summary>The <c>guide.json</c> document.</summary>
    public static string Serialize(ExportDocument guide)
    {
        ArgumentNullException.ThrowIfNull(guide);
        var sections = guide.HasOtherRows;
        var file = new NativeGuideFile(
            FormatName,
            sections ? SectionsSchemaVersion : SchemaVersion,
            Generator,
            Utc(guide.ExportedUtc),
            new NativeGuide(
                guide.GuideId,
                guide.Title,
                guide.DescriptionHtml,
                guide.DescriptionText,
                Name(guide.Status),
                guide.Language,
                guide.OwnerName,
                guide.SourceDomain,
                Utc(guide.CreatedUtc),
                Utc(guide.UpdatedUtc),
                [.. guide.Steps.Where(s => s.Kind != StepKind.Step || s.Number is not null).Select(s => (s.Kind switch
                {
                    StepKind.Section => new NativeStep(s.Id, Name(s.Kind), null, null, s.InstructionText, null, null, null, null, null, null),
                    StepKind.Callout => new NativeStep(s.Id, Name(s.Kind), null, null, null, s.InstructionHtml, s.InstructionText, null, null, null, null)
                    {
                        Style = Name(s.CalloutStyle ?? CalloutStyle.Note),
                    },
                    _ => new NativeStep(
                        s.Id,
                        sections ? Name(s.Kind) : null,
                        s.Number,
                        Name(s.ActionType),
                        null,
                        s.InstructionHtml,
                        s.InstructionText,
                        s.PageUrl,
                        s.PageTitle,
                        s.TypedValue,
                        s.Image is { } image ? new NativeImage(image.RelativePath, image.ContentType, image.Width, image.Height) : null),
                }) with { CopiedFrom = s.CopiedFrom is { } from ? new NativeSource(from.GuideId, from.StepId) : null })]));
        return JsonSerializer.Serialize(file, JsonOptions) + "\n";
    }

    private static string Name<TEnum>(TEnum value)
        where TEnum : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

/// <summary>The root of <c>guide.json</c> (schema version 1, or 2 for a guide with section headings).</summary>
public sealed record NativeGuideFile(string Format, int SchemaVersion, string Generator, DateTime ExportedUtc, NativeGuide Guide);

public sealed record NativeGuide(
    Guid Id,
    string Title,
    string DescriptionHtml,
    string DescriptionText,
    string Status,
    string Language,
    string Owner,
    string? SourceDomain,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    IReadOnlyList<NativeStep> Steps);

/// <summary>
/// An entry of <c>steps</c>. In version 2 (GEN-06) <see cref="Kind"/> is <c>step</c>, <c>section</c> or <c>callout</c>
/// (EDT-07); a section has only its <see cref="Title"/>, a callout its <see cref="Style"/> and text, a step everything
/// else. Version 1 has no kind: every entry is a step.
/// </summary>
public sealed record NativeStep(
    Guid Id,
    string? Kind,
    int? Number,
    string? Action,
    string? Title,
    string? InstructionHtml,
    string? InstructionText,
    string? PageUrl,
    string? PageTitle,
    string? TypedValue,
    NativeImage? Image)
{
    /// <summary>EDT-07: a callout's style: <c>tip</c>, <c>note</c>, <c>warning</c> or <c>danger</c>.</summary>
    public string? Style { get; init; }

    /// <summary>
    /// EDT-11 (ADR 0077): the guide and row this entry was copied from, on the server the file came from; left out for
    /// a row that was not copied. Adding it did not change the schema version.
    /// </summary>
    public NativeSource? CopiedFrom { get; init; }
}

public sealed record NativeImage(string Path, string MediaType, int Width, int Height);

/// <summary>EDT-11: where a row was copied from, by id only: a file never names a guide its reader may not see.</summary>
public sealed record NativeSource(Guid GuideId, Guid StepId);
