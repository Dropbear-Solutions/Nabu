using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using SkiaSharp;
using UglyToad.PdfPig;

namespace Nabu.IntegrationTests.Infrastructure;

/// <summary>An export as the API returns it; ADR 0074: of a guide or of a page.</summary>
public sealed record ExportDto(
    Guid Id,
    Guid? GuideId,
    Guid? PageId,
    string Format,
    string Status,
    int Progress,
    string? FileName,
    string? DownloadUrl,
    string? FailureReason,
    DateTime CreatedUtc,
    DateTime? ExpiresUtc)
{
    /// <summary>The address of the exports of what was exported.</summary>
    public string ItemPath => PageId is { } page ? Exports.PagePath(page) : Exports.Path(GuideId!.Value);
}

/// <summary>Requests exports through the API, runs their job and opens the files they produce.</summary>
public static class Exports
{
    public static string Path(Guid guideId) => $"/api/v1/guides/{guideId}/exports";

    /// <summary>ADR 0074: the exports of a page.</summary>
    public static string PagePath(Guid pageId) => $"/api/v1/pages/{pageId}/exports";

    /// <summary>ADR 0074: asks for an export of a page with the browser's cookies, as the page's Export menu does.</summary>
    public static Task<HttpResponseMessage> RequestPageExportAsync(this TestBrowser browser, Guid pageId, string format) =>
        browser.SendJsonAsync(HttpMethod.Post, PagePath(pageId), new { format });

    /// <summary>Asks for an export with the browser's cookies, as the Export menu does.</summary>
    public static Task<HttpResponseMessage> RequestExportAsync(this TestBrowser browser, Guid guideId, string format) =>
        browser.SendJsonAsync(HttpMethod.Post, Path(guideId), new { format });

    /// <summary>Asks for an export with a bearer token, as an API client would.</summary>
    public static Task<HttpResponseMessage> RequestExportAsync(this HttpClient client, Guid guideId, string format) =>
        client.PostAsJsonAsync(Path(guideId), new { format }, TestContext.Current.CancellationToken);

    /// <summary>Requests an export, runs the job, and returns its final status and the downloaded file.</summary>
    public static async Task<(ExportDto Export, HttpResponseMessage Download, byte[] File)> ExportAsync(
        NabuAppFactory factory, HttpClient client, Func<Task<HttpResponseMessage>> request)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        var accepted = await request();
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var queued = (await accepted.Content.ReadFromJsonAsync<ExportDto>(TestContext.Current.CancellationToken))!;
        queued.Status.Should().Be("Queued");
        accepted.Headers.Location!.OriginalString.Should().Be($"{queued.ItemPath}/{queued.Id}");

        await factory.RunJobsAsync();

        var export = (await client.GetFromJsonAsync<ExportDto>(accepted.Headers.Location, TestContext.Current.CancellationToken))!;
        export.Status.Should().Be("Succeeded", export.FailureReason);
        export.DownloadUrl.Should().Be($"{queued.ItemPath}/{queued.Id}/file");
        var download = await client.GetAsync(new Uri(export.DownloadUrl!, UriKind.Relative), TestContext.Current.CancellationToken);
        download.StatusCode.Should().Be(HttpStatusCode.OK);
        return (export, download, await download.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Every entry of a zip, by name, in the order they were written.</summary>
    public static IReadOnlyList<KeyValuePair<string, byte[]>> ZipEntries(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return [.. archive.Entries.Select(e =>
        {
            using var stream = e.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return KeyValuePair.Create(e.FullName, copy.ToArray());
        })];
    }

    /// <summary>The words of every page of a PDF, separated by spaces.</summary>
    public static string PdfText(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        return string.Join(' ', document.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
    }

    /// <summary>The images embedded in a PDF, as PNG.</summary>
    public static IReadOnlyList<byte[]> PdfImages(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var images = new List<byte[]>();
        foreach (var image in document.GetPages().SelectMany(p => p.GetImages()))
        {
            if (image.TryGetPng(out var png))
            {
                images.Add(png);
            }
            else
            {
                // A JPEG (DCT) image can be decoded as it is.
                using var bitmap = SKBitmap.Decode(image.RawBytes.ToArray());
                bitmap.Should().NotBeNull("every image in the PDF must be readable");
                using var encoded = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
                images.Add(encoded.ToArray());
            }
        }

        return images;
    }

    /// <summary>Everything a person could read in an export: the text of a PDF or an HTML page, or every file in a zip (a Word document is one).</summary>
    public static string ReadableText(byte[] file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var raw = Encoding.Latin1.GetString(file);
        if (file.AsSpan().StartsWith("<!doctype html>"u8))
        {
            return Encoding.UTF8.GetString(file);
        }

        return file.AsSpan().StartsWith("%PDF"u8)
            ? raw + "\n" + PdfText(file)
            : raw + "\n" + string.Join('\n', ZipEntries(file).Select(e => e.Key + "\n" + Encoding.UTF8.GetString(e.Value)));
    }
}
