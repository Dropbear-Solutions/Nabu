using System.ComponentModel.DataAnnotations;

namespace Nabu.Infrastructure.Exports;

/// <summary>EXP-01, EXP-02 and EXP-09: <c>Export</c> settings.</summary>
public sealed class ExportOptions
{
    public const string SectionName = "Export";

    /// <summary>PDF export prints with headless Chromium. Turn it off on a server that cannot run Chromium.</summary>
    public bool PdfEnabled { get; set; } = true;

    /// <summary>
    /// A Chromium (or Chrome) executable to print with, instead of the headless shell that Playwright installs under
    /// <c>PLAYWRIGHT_BROWSERS_PATH</c>. The Docker image ships the headless shell, so this is normally empty.
    /// </summary>
    public string? ChromiumExecutablePath { get; set; }

    /// <summary>
    /// NFR-05: start Chromium when the server starts (on servers that run background jobs), so no PDF export waits
    /// for it to launch. Off, the first PDF export starts it.
    /// </summary>
    public bool StartChromiumAtStartup { get; set; } = true;

    /// <summary>How long printing one PDF may take before the attempt is abandoned.</summary>
    public TimeSpan PdfTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How many PDFs are printed at the same time; further exports wait their turn.</summary>
    [Range(1, 16)]
    public int MaxConcurrentPdfs { get; set; } = 2;

    /// <summary>How many exports one person may have waiting or running at once.</summary>
    [Range(1, 100)]
    public int MaxPendingPerUser { get; set; } = 5;
}
