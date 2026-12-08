using System.Globalization;
using System.Text;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// EXP-03 (ADR 0061): one HTML file that holds everything it shows: its styles, and every image (the flattened
/// screenshots, PRV-02, and the workspace's logo, BRD-02) as a <c>data:</c> address. It opens offline in any browser,
/// has no script, and its Content Security Policy lets it load nothing from anywhere, not even from the folder it is
/// saved in. The images are streamed into the file in base64, never held in memory as one long string.
/// </summary>
internal sealed class HtmlGuideExporter(IStringLocalizer l) : IGuideExporter
{
    public const string ImagePolicy = "img-src data:";

    /// <summary>Base64 turns 3 bytes into 4 characters, so chunks of a multiple of 3 join up without padding.</summary>
    private const int ChunkBytes = 3 * 16 * 1024;

    public ExportFormat Format => ExportFormat.Html;

    public async Task WriteAsync(ExportDocument guide, Stream output, ExportProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(progress);

        // Each image's place in the page is marked with a name nobody could have typed, and filled in as the page is written.
        var marker = "nabu-image-" + Guid.NewGuid().ToString("N") + "-";
        var images = new List<ExportImage>();
        var html = GuidePrintView.Render(guide, l, ImagePolicy, image =>
        {
            images.Add(image);
            return Token(marker, images.Count - 1);
        }, page: true);

        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 64 * 1024, leaveOpen: true);
        var position = 0;
        for (var i = 0; i < images.Count; i++)
        {
            var token = Token(marker, i);
            var at = html.IndexOf(token, position, StringComparison.Ordinal);
            await writer.WriteAsync(html.AsMemory(position, at - position), cancellationToken);
            await writer.WriteAsync(("data:" + images[i].ContentType + ";base64,").AsMemory(), cancellationToken);
            await WriteBase64Async(writer, guide.ImagePath(images[i]), cancellationToken);
            position = at + token.Length;
            await progress.ReportAsync((i + 1) * 100 / (images.Count + 1), cancellationToken);
        }

        await writer.WriteAsync(html.AsMemory(position), cancellationToken);
        await writer.FlushAsync(cancellationToken);
        await progress.ReportAsync(100, cancellationToken);
    }

    private static string Token(string marker, int index) => marker + index.ToString(CultureInfo.InvariantCulture) + "-";

    private static async Task WriteBase64Async(StreamWriter writer, string path, CancellationToken cancellationToken)
    {
        var bytes = new byte[ChunkBytes];
        var chars = new char[ChunkBytes / 3 * 4];
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        int read;
        while ((read = await file.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken)) > 0)
        {
            var count = Convert.ToBase64CharArray(bytes, 0, read, chars, 0);
            await writer.WriteAsync(chars.AsMemory(0, count), cancellationToken);
        }
    }
}
