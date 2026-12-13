using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Jobs;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// NFR-05 (ADR 0061 amended): "reuse one warm Chromium instance". Starts the server's Chromium a few seconds after the
/// server has started, on servers that print PDFs (<see cref="ExportOptions.PdfEnabled"/>) and run background jobs
/// (exports are jobs), so not even the first PDF after a start waits for Chromium to launch. Turned off with
/// <see cref="ExportOptions.StartChromiumAtStartup"/>. If Chromium cannot start, the server runs on and the first PDF
/// export reports it, as before.
/// </summary>
internal sealed partial class ChromiumWarmUp(
    ChromiumHost chromium,
    IOptions<ExportOptions> exports,
    IOptions<JobOptions> jobs,
    ILogger<ChromiumWarmUp> logger) : BackgroundService
{
    /// <summary>How long after start-up Chromium is started, so it does not compete with the server's own start.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = exports.Value;
        if (!settings.PdfEnabled || !settings.StartChromiumAtStartup || !jobs.Value.WorkerEnabled)
        {
            return;
        }

        try
        {
            await Task.Delay(Delay, stoppingToken);
            await chromium.WarmUpAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server is stopping.
        }
        catch (ExportUnavailableException ex)
        {
            LogCannotWarmUp(ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chromium could not be started ahead of PDF exports; the first PDF export will say why.")]
    private partial void LogCannotWarmUp(Exception exception);
}
