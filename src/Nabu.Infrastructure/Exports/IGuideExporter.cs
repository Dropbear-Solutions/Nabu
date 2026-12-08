using System.IO.Compression;
using System.Text;
using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>Writes a guide in one export format.</summary>
public interface IGuideExporter
{
    ExportFormat Format { get; }

    /// <summary>Writes the export of <paramref name="guide"/> to <paramref name="output"/>, reporting progress from 0 to 100.</summary>
    /// <exception cref="ExportUnavailableException">This server cannot produce the format; trying again will not help.</exception>
    Task WriteAsync(ExportDocument guide, Stream output, ExportProgress progress, CancellationToken cancellationToken);
}

/// <summary>Reports the progress of one phase of an export (0 to 100) as a part of the whole (<c>from</c> to <c>to</c>).</summary>
public sealed class ExportProgress(Func<int, CancellationToken, Task> report, int from = 0, int to = 100)
{
    public static ExportProgress None { get; } = new((_, _) => Task.CompletedTask);

    public Task ReportAsync(int percent, CancellationToken cancellationToken) =>
        report(from + ((to - from) * Math.Clamp(percent, 0, 100) / 100), cancellationToken);

    /// <summary>The part of this phase from <paramref name="start"/> to <paramref name="end"/> percent, as a phase of its own.</summary>
    public ExportProgress Part(int start, int end) =>
        new(report, from + ((to - from) * start / 100), from + ((to - from) * end / 100));
}

/// <summary>The server cannot produce an export at all (for example, Chromium is missing). The message is shown to the person.</summary>
public sealed class ExportUnavailableException : Exception
{
    public ExportUnavailableException()
    {
    }

    public ExportUnavailableException(string message)
        : base(message)
    {
    }

    public ExportUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Writes the zip exports: a document and the step images.</summary>
internal static class ZipExport
{
    public static async Task AddTextAsync(ZipArchive zip, string name, string text, DateTime modifiedUtc, CancellationToken cancellationToken)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(DateTime.SpecifyKind(modifiedUtc, DateTimeKind.Utc));
        await using var stream = await entry.OpenAsync(cancellationToken);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        await stream.WriteAsync(bytes, cancellationToken);
    }

    /// <summary>Adds every step image as <c>images/step-001.png</c>. PNGs are already compressed, so they are stored.</summary>
    public static async Task AddImagesAsync(ZipArchive zip, ExportDocument guide, ExportProgress progress, CancellationToken cancellationToken)
    {
        var images = guide.Steps.Select(s => s.Image).OfType<ExportImage>().ToList();
        for (var i = 0; i < images.Count; i++)
        {
            var entry = zip.CreateEntry(images[i].RelativePath, CompressionLevel.NoCompression);
            entry.LastWriteTime = new DateTimeOffset(DateTime.SpecifyKind(guide.ExportedUtc, DateTimeKind.Utc));
            await using (var target = await entry.OpenAsync(cancellationToken))
            await using (var source = File.OpenRead(guide.ImagePath(images[i])))
            {
                await source.CopyToAsync(target, cancellationToken);
            }

            await progress.ReportAsync((i + 1) * 100 / images.Count, cancellationToken);
        }
    }

    public static string FormatDate(DateTime utc) => utc.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
