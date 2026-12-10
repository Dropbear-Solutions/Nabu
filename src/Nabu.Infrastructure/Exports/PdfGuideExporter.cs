using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Nabu.Core.Guides;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// EXP-01: prints the guide's print view (<see cref="GuidePrintView"/>) to an A4 PDF with headless Chromium, driven
/// by Playwright. Chromium runs with JavaScript off, and every request it makes is answered from memory or refused:
/// the page and its images come from a made-up origin that only exists inside this browser, so printing never
/// touches the network or the file system. The PDF is tagged and has an outline, for screen readers and navigation.
/// NFR-05 (ADR 0061): Chromium is started once and kept warm (<see cref="ChromiumHost"/>); each PDF is printed in a
/// browser context of its own, closed afterwards.
/// </summary>
internal sealed class PdfGuideExporter(IOptions<ExportOptions> options, ChromiumHost chromium, IStringLocalizer l) : IGuideExporter, IDisposable
{
    public const string Unavailable = "PDF export is not available on this server. Ask your administrator to install Chromium for Nabu, or export to Word, HTML or Markdown instead.";

    /// <summary>A reserved domain (RFC 2606): no request to it can leave the browser, because every one is routed.</summary>
    private const string Origin = "https://export.nabu.invalid";

    private readonly SemaphoreSlim _gate = new(options.Value.MaxConcurrentPdfs);

    public ExportFormat Format => ExportFormat.Pdf;

    public async Task WriteAsync(ExportDocument guide, Stream output, ExportProgress progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(progress);
        var settings = options.Value;
        if (!settings.PdfEnabled)
        {
            throw new ExportUnavailableException(Unavailable);
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(settings.PdfTimeout);
            var pdf = await PrintAsync(guide, settings, progress, timeout.Token);
            await output.WriteAsync(pdf, cancellationToken);
            await progress.ReportAsync(100, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<byte[]> PrintAsync(ExportDocument guide, ExportOptions settings, ExportProgress progress, CancellationToken cancellationToken)
    {
        await using var context = await chromium.NewContextAsync(
            new BrowserNewContextOptions
            {
                JavaScriptEnabled = false,
                AcceptDownloads = false,
                ServiceWorkers = ServiceWorkerPolicy.Block,
            },
            cancellationToken);

        // Playwright calls take no cancellation token: closing this export's context ends whatever is waiting on it.
        await using (cancellationToken.Register(() => _ = context.CloseAsync()))
        {
            var html = GuidePrintView.Render(guide, Origin, l);
            var images = guide.Steps.Select(s => s.Image).Append(guide.Branding.Logo).OfType<ExportImage>()
                .ToDictionary(i => $"{Origin}/{i.RelativePath}", StringComparer.Ordinal);
            await context.RouteAsync("**/*", route => FulfilAsync(route, guide, html, images));

            var page = await context.NewPageAsync();
            await page.GotoAsync($"{Origin}/index.html", new PageGotoOptions
            {
                WaitUntil = WaitUntilState.Load,
                Timeout = (float)settings.PdfTimeout.TotalMilliseconds,
            });
            cancellationToken.ThrowIfCancellationRequested();
            await progress.ReportAsync(40, cancellationToken);

            var pdf = await page.PdfAsync(new PagePdfOptions
            {
                Format = "A4",
                PrintBackground = true,
                DisplayHeaderFooter = true,
                HeaderTemplate = "<span></span>",
                FooterTemplate = GuidePrintView.Footer(guide.Title, guide.Branding.Footer, guide.Branding.Credit ? l["Made with Nabu"].Value : null),
                Margin = new Margin { Top = "14mm", Right = "14mm", Bottom = guide.Branding.Footer is null ? "16mm" : "21mm", Left = "14mm" },
                Tagged = true,
                Outline = true,
            });
            cancellationToken.ThrowIfCancellationRequested();
            await progress.ReportAsync(90, cancellationToken);
            return pdf;
        }
    }

    private static Task FulfilAsync(IRoute route, ExportDocument guide, string html, Dictionary<string, ExportImage> images)
    {
        var url = route.Request.Url;
        if (url == $"{Origin}/index.html")
        {
            return route.FulfillAsync(new RouteFulfillOptions { Status = 200, ContentType = "text/html; charset=utf-8", Body = html });
        }

        return images.TryGetValue(url, out var image)
            ? route.FulfillAsync(new RouteFulfillOptions { Status = 200, ContentType = image.ContentType, Path = guide.ImagePath(image) })
            : route.AbortAsync("blockedbyclient");
    }
}
