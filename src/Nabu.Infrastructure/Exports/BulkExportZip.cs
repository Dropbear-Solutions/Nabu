using System.Globalization;
using System.IO.Compression;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Core.Storage;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// LIB-09 (ADR 0032): the files of a bulk export. While it runs, each guide's export is stored on its own (a part); at
/// the end the parts are packed into one zip, kept and served like a single export.
/// </summary>
internal static class BulkExportFiles
{
    public const string Folder = ExportFileNames.Folder + "/bulk";

    /// <summary>A guide's own export while the bulk export runs: <c>exports/bulk/{bulkActionId}/007.zip</c>.</summary>
    public static string PartKey(Guid bulkActionId, int position, ExportFormat format)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{Folder}/{bulkActionId:N}/{position:D3}.{ExportFileNames.Extension(format)}");
        BlobKeys.EnsureValid(key);
        return key;
    }

    /// <summary>The finished zip: <c>exports/bulk/{bulkActionId}.zip</c>. Never served by <c>/media</c>.</summary>
    public static string ZipKey(Guid bulkActionId)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{Folder}/{bulkActionId:N}.zip");
        BlobKeys.EnsureValid(key);
        return key;
    }

    /// <summary>The name the browser saves the zip under, in the current language: <c>Guides 2026-12-07 (Markdown).zip</c>.</summary>
    public static string FileName(ExportFormat format, DateTime utc, IStringLocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        var date = utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string name = format switch
        {
            ExportFormat.Pdf => l["Guides {0} (PDF)", date],
            ExportFormat.Markdown => l["Guides {0} (Markdown)", date],
            ExportFormat.Html => l["Guides {0} (HTML)", date],
            ExportFormat.Word => l["Guides {0} (Word)", date],
            _ => l["Guides {0} (Nabu guide files)", date],
        };
        return ExportFileNames.BaseName(name) + ".zip";
    }

    /// <summary>
    /// <paramref name="baseName"/> + <paramref name="suffix"/>, or <c>baseName (2)</c> and so on when a name already in
    /// <paramref name="used"/> matches whatever its case (Windows and macOS would put both in one file).
    /// </summary>
    public static string UniqueName(ISet<string> used, string baseName, string suffix)
    {
        ArgumentNullException.ThrowIfNull(used);
        var name = baseName + suffix;
        for (var n = 2; !used.Add(name); n++)
        {
            name = string.Create(CultureInfo.InvariantCulture, $"{baseName} ({n}){suffix}");
        }

        return name;
    }
}

/// <summary>
/// LIB-09: writes a bulk export's zip. Each guide's export goes in under a name from its title, unique in the zip: a
/// PDF, Word document, HTML file or Nabu guide file as it is, and a Markdown export (itself a zip) unpacked into a
/// folder of its own, so every guide's <c>guide.md</c> reads correctly with its images once the zip is unpacked. Files
/// that are compressed already (PDFs, Word documents, zips, PNGs) are stored, not compressed again.
/// </summary>
internal sealed class BulkExportZip(ZipArchive zip, ExportFormat format, string workFolder, DateTime modifiedUtc)
{
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    private DateTimeOffset Modified => new(DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc));

    /// <summary>Adds one guide's export, read from <paramref name="content"/>, under <paramref name="baseName"/>.</summary>
    public async Task AddAsync(string baseName, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        switch (format)
        {
            case ExportFormat.Markdown:
                await AddFolderAsync(BulkExportFiles.UniqueName(_names, baseName, string.Empty), content, cancellationToken);
                break;
            case ExportFormat.Html:
                // EXP-03: text, with its images in base64, compresses well.
                await AddFileAsync(BulkExportFiles.UniqueName(_names, baseName, ExportFileNames.Suffix(format)), content, cancellationToken, CompressionLevel.Optimal);
                break;
            default:
                await AddFileAsync(BulkExportFiles.UniqueName(_names, baseName, ExportFileNames.Suffix(format)), content, cancellationToken);
                break;
        }
    }

    private async Task AddFileAsync(string name, Stream content, CancellationToken cancellationToken, CompressionLevel compression = CompressionLevel.NoCompression)
    {
        var entry = zip.CreateEntry(name, compression);
        entry.LastWriteTime = Modified;
        await using var target = await entry.OpenAsync(cancellationToken);
        await content.CopyToAsync(target, cancellationToken);
    }

    private async Task AddFolderAsync(string folder, Stream content, CancellationToken cancellationToken)
    {
        // A zip is read from its end, so the part is copied to a file first: the blob store may not seek.
        var copy = Path.Combine(workFolder, "part.zip");
        await using (var file = new FileStream(copy, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await content.CopyToAsync(file, cancellationToken);
        }

        await using var input = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var part = await ZipArchive.CreateAsync(input, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: null, cancellationToken);
        foreach (var source in part.Entries)
        {
            // The part is Nabu's own Markdown export (guide.md or page.md, and images/); anything unexpected is left out.
            var path = source.FullName;
            if (path.Length == 0 || path.EndsWith('/') || path.StartsWith('/') || path.Contains('\\', StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal))
            {
                continue;
            }

            var compression = path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
            var entry = zip.CreateEntry(folder + "/" + path, compression);
            entry.LastWriteTime = source.LastWriteTime;
            await using var from = await source.OpenAsync(cancellationToken);
            await using var to = await entry.OpenAsync(cancellationToken);
            await from.CopyToAsync(to, cancellationToken);
        }
    }
}
