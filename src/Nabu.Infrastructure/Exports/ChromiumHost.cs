using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace Nabu.Infrastructure.Exports;

/// <summary>
/// NFR-05 (ADR 0061): one headless Chromium for the whole server, started when the server starts
/// (<see cref="ChromiumWarmUp"/>) or else by the first PDF export, and then kept warm.
/// Every export gets a browser context of its own (its own cookies, storage and routes, nothing shared with any other
/// export), closed when the export is done. A browser that crashed or was closed is started again by the next export.
/// Supersedes ADR 0017's "one Chromium per export", whose start-up cost every PDF paid.
/// </summary>
public sealed partial class ChromiumHost(IOptions<ExportOptions> options, ILogger<ChromiumHost> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _launch = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private bool _disposed;

    /// <summary>A new, isolated browser context; the caller closes it.</summary>
    /// <exception cref="ExportUnavailableException">Chromium cannot be started on this server.</exception>
    public async Task<IBrowserContext> NewContextAsync(BrowserNewContextOptions contextOptions, CancellationToken cancellationToken)
    {
        var browser = await BrowserAsync(cancellationToken);
        try
        {
            return await browser.NewContextAsync(contextOptions);
        }
        catch (PlaywrightException ex) when (!browser.IsConnected)
        {
            // It stopped between the check and the call: start it again, once.
            LogRestarting(ex);
            return await (await BrowserAsync(cancellationToken)).NewContextAsync(contextOptions);
        }
    }

    /// <summary>Whether Chromium is running now.</summary>
    public bool IsRunning => _browser is { IsConnected: true };

    /// <summary>Starts Chromium now if it is not running, so the next PDF export does not wait for it.</summary>
    /// <exception cref="ExportUnavailableException">Chromium cannot be started on this server.</exception>
    public async Task WarmUpAsync(CancellationToken cancellationToken) => await BrowserAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_browser is not null)
        {
            try
            {
                await _browser.CloseAsync();
            }
            catch (PlaywrightException)
            {
                // Already gone.
            }

            await _browser.DisposeAsync();
        }

        _playwright?.Dispose();
        _launch.Dispose();
    }

    private async Task<IBrowser> BrowserAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_browser is { IsConnected: true } running)
        {
            return running;
        }

        await _launch.WaitAsync(cancellationToken);
        try
        {
            if (_browser is { IsConnected: true } started)
            {
                return started;
            }

            if (_browser is not null)
            {
                await _browser.DisposeAsync();
                _browser = null;
            }

            _playwright ??= await Playwright.CreateAsync();
            var settings = options.Value;
            _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                ExecutablePath = string.IsNullOrWhiteSpace(settings.ChromiumExecutablePath) ? null : settings.ChromiumExecutablePath,
                Timeout = 60_000,
            });
            _browser.Disconnected += (_, _) =>
            {
                // Closing it when the server stops is expected; a crash is not.
                if (!_disposed)
                {
                    LogStopped();
                }
            };
            LogStarted(_browser.Version);
            return _browser;
        }
        catch (PlaywrightException ex) when (ex.Message.Contains("Executable doesn't exist", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("Failed to launch", StringComparison.OrdinalIgnoreCase))
        {
            LogCannotStart(ex);
            throw new ExportUnavailableException(PdfGuideExporter.Unavailable, ex);
        }
        finally
        {
            _launch.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Chromium {Version} started for PDF exports; it stays running for the next ones.")]
    private partial void LogStarted(string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chromium for PDF exports stopped; the next export starts it again.")]
    private partial void LogStopped();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chromium was no longer running; starting it again.")]
    private partial void LogRestarting(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Chromium could not be started for PDF export. Install it with the Playwright CLI or set Export:ChromiumExecutablePath.")]
    private partial void LogCannotStart(Exception exception);
}
