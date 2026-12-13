using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nabu.Core.Guides;
using Nabu.Core.Privacy;
using SkiaSharp;

namespace Nabu.Infrastructure.Privacy;

/// <summary>PRV-10 (ADR 0042): how screenshots are read. Section <c>Redaction:Ocr</c>.</summary>
public sealed partial class OcrOptions
{
    public const string SectionName = "Redaction:Ocr";

    /// <summary>False turns OCR off: step text is still masked, but nothing in screenshots is found.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The OCR program: <c>Tesseract</c>, the only one Nabu has, or <c>None</c>, which turns OCR off as
    /// <see cref="Enabled"/> false does. Any other value turns OCR off with a warning.
    /// </summary>
    public string Engine { get; set; } = TesseractEngine;

    /// <summary>The Tesseract program (5.x), from the server's packages.</summary>
    public string Command { get; set; } = "tesseract";

    /// <summary>
    /// A folder holding Tesseract's language data (<c>eng.traineddata</c> and the others) to use instead of the data
    /// installed with the program. Empty (the default): the installed data.
    /// </summary>
    public string TessdataPath { get; set; } = string.Empty;

    /// <summary>Tesseract's language codes, joined with +, such as <c>eng</c> or <c>eng+deu</c>; each needs its language data installed.</summary>
    public string Languages { get; set; } = "eng";

    /// <summary>Tesseract's page segmentation mode: 11 finds as much text as it can, in no particular order, which suits screens.</summary>
    public int PageSegmentationMode { get; set; } = 11;

    /// <summary>Words read with less confidence (0 to 100) are not used.</summary>
    public double MinConfidence { get; set; } = 40;

    /// <summary>Screenshots narrower than this are read at twice their size: Tesseract reads small screen text badly.</summary>
    public int UpscaleBelowWidth { get; set; } = 1600;

    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>How many screenshots are read at once; OCR uses a processor core each.</summary>
    public int MaxConcurrency { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);

    internal const string TesseractEngine = "Tesseract";

    internal const string NoEngine = "None";

    internal bool LanguagesAreValid => LanguagesPattern().IsMatch(Languages ?? string.Empty);

    [GeneratedRegex("^[a-z_]{3,16}(\\+[a-z_]{3,16}){0,7}$")]
    private static partial Regex LanguagesPattern();
}

/// <summary>PRV-10: reads the words in a screenshot, on the server only (no cloud OCR).</summary>
public interface IOcrEngine
{
    /// <summary>Whether OCR can run on this server (configured on, and the program found); checked once.</summary>
    bool IsAvailable { get; }

    /// <summary>The lines of words in the image, in its pixels; null when OCR is not available or failed (logged).</summary>
    Task<IReadOnlyList<OcrLine>?> ReadAsync(byte[] image, CancellationToken cancellationToken);
}

/// <summary>
/// PRV-10 (ADR 0042): OCR with the <c>tesseract</c> program installed on the server (Q12): the image goes to its
/// standard input and the word boxes come back as TSV, with no shell, fixed arguments and a time limit. The .NET wrapper
/// was not used: it loads native libraries by version-specific names that Linux distributions do not ship.
/// </summary>
public sealed partial class TesseractOcrEngine(IOptions<OcrOptions> options, ILogger<TesseractOcrEngine> logger) : IOcrEngine, IDisposable
{
    private readonly Lazy<bool> _available = new(() => Probe(options.Value, logger));
    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.Value.MaxConcurrency));

    public bool IsAvailable => _available.Value;

    public async Task<IReadOnlyList<OcrLine>?> ReadAsync(byte[] image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!IsAvailable)
        {
            return null;
        }

        var settings = options.Value;
        var (input, scale) = Prepare(image, settings.UpscaleBelowWidth);
        if (input is null)
        {
            return null;
        }

        await _slots.WaitAsync(cancellationToken);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var tsv = await RunAsync(settings, input, cancellationToken);
            Observability.NabuTelemetry.OcrDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
            return tsv is null ? null : Parse(tsv, scale, settings.MinConfidence);
        }
        finally
        {
            _slots.Release();
        }
    }

    public void Dispose() => _slots.Dispose();

    /// <summary>Lines of words from Tesseract's TSV: level 5 rows are words, grouped by page, block, paragraph and line.</summary>
    internal static IReadOnlyList<OcrLine> Parse(string tsv, double scale, double minConfidence)
    {
        var lines = new List<(string Key, List<OcrWord> Words)>();
        foreach (var row in tsv.Split('\n').Skip(1))
        {
            var cells = row.TrimEnd('\r').Split('\t');
            if (cells.Length < 12 || cells[0] != "5"
                || !double.TryParse(cells[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var confidence) || confidence < minConfidence
                || string.IsNullOrWhiteSpace(cells[11]))
            {
                continue;
            }

            if (!int.TryParse(cells[6], CultureInfo.InvariantCulture, out var left) || !int.TryParse(cells[7], CultureInfo.InvariantCulture, out var top)
                || !int.TryParse(cells[8], CultureInfo.InvariantCulture, out var width) || !int.TryParse(cells[9], CultureInfo.InvariantCulture, out var height))
            {
                continue;
            }

            var key = string.Join('.', cells[1], cells[2], cells[3], cells[4]);
            var box = new ImageRect((int)Math.Floor(left / scale), (int)Math.Floor(top / scale), (int)Math.Ceiling(width / scale), (int)Math.Ceiling(height / scale));
            if (lines.Count == 0 || lines[^1].Key != key)
            {
                lines.Add((key, []));
            }

            lines[^1].Words.Add(new OcrWord(cells[11].Trim(), box, confidence));
        }

        return [.. lines.Select(l => new OcrLine(l.Words))];
    }

    /// <summary>The image as Tesseract will read it: PNG, at twice the size when it is narrow. Null if it cannot be decoded.</summary>
    private static (byte[]? Input, double Scale) Prepare(byte[] image, int upscaleBelowWidth)
    {
        using var bitmap = SKBitmap.Decode(image);
        if (bitmap is null)
        {
            return (null, 1);
        }

        var scale = bitmap.Width < upscaleBelowWidth ? 2 : 1;
        using var scaled = scale == 1 ? null : bitmap.Resize(new SKImageInfo(bitmap.Width * scale, bitmap.Height * scale), new SKSamplingOptions(SKCubicResampler.Mitchell));
        using var data = (scaled ?? bitmap).Encode(SKEncodedImageFormat.Png, 100);
        return (data?.ToArray(), scale);
    }

    private async Task<string?> RunAsync(OcrOptions settings, byte[] input, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(settings.Command)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (!string.IsNullOrWhiteSpace(settings.TessdataPath))
        {
            start.ArgumentList.Add("--tessdata-dir");
            start.ArgumentList.Add(settings.TessdataPath);
        }

        foreach (var argument in new[] { "stdin", "stdout", "-l", settings.Languages, "--psm", settings.PageSegmentationMode.ToString(CultureInfo.InvariantCulture), "tsv" })
        {
            start.ArgumentList.Add(argument);
        }

        SingleThreaded(start);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds)));
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var tsv = await output;
            if (process.ExitCode != 0)
            {
                LogFailed(process.ExitCode, Truncate(await errors));
                return null;
            }

            return tsv;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Kill(process);
            LogTimedOut(settings.TimeoutSeconds);
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            Kill(process);
            LogFailed(-1, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// One thread per Tesseract process: Nabu runs up to <see cref="OcrOptions.MaxConcurrency"/> of them side by side,
    /// and Tesseract's OpenMP threads, each process taking every core, make two at once over 100 times slower than one.
    /// </summary>
    private static void SingleThreaded(ProcessStartInfo start) => start.Environment["OMP_THREAD_LIMIT"] = "1";

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // It had not started, or has just ended.
        }
    }

    private static string Truncate(string text) => text.Length > 500 ? text[..500] : text;

    /// <summary>Runs <c>tesseract --version</c> once; OCR is off (with a warning) when it cannot run.</summary>
    private static bool Probe(OcrOptions settings, ILogger logger)
    {
        if (!settings.Enabled || string.Equals(settings.Engine, OcrOptions.NoEngine, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(settings.Engine, OcrOptions.TesseractEngine, StringComparison.OrdinalIgnoreCase))
        {
            LogUnknownEngine(logger, settings.Engine);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(settings.TessdataPath) && !Directory.Exists(settings.TessdataPath))
        {
            LogMissingTessdata(logger, settings.TessdataPath);
            return false;
        }

        if (!settings.LanguagesAreValid)
        {
            LogBadLanguages(logger, settings.Languages);
            return false;
        }

        try
        {
            var start = new ProcessStartInfo(settings.Command, "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            SingleThreaded(start);
            using var process = Process.Start(start);
            if (process is null || !process.WaitForExit(10_000) || process.ExitCode != 0)
            {
                LogUnavailable(logger, settings.Command);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            LogUnavailable(logger, settings.Command);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "OCR is off: the program {Command} could not be run. Install Tesseract 5 (the tesseract-ocr package), or set Redaction:Ocr:Enabled to false.")]
    private static partial void LogUnavailable(ILogger logger, string command);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OCR is off: Redaction:Ocr:Engine \"{Engine}\" is not known. Use Tesseract, or None to turn OCR off.")]
    private static partial void LogUnknownEngine(ILogger logger, string engine);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OCR is off: the folder Redaction:Ocr:TessdataPath names, {Path}, does not exist. Leave it empty to use the language data installed with Tesseract.")]
    private static partial void LogMissingTessdata(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OCR is off: Redaction:Ocr:Languages \"{Languages}\" is not a list of Tesseract language codes such as eng or eng+deu.")]
    private static partial void LogBadLanguages(ILogger logger, string languages);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OCR of a screenshot failed (exit code {ExitCode}): {Error}")]
    private partial void LogFailed(int exitCode, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OCR of a screenshot took longer than {Seconds} seconds and was stopped.")]
    private partial void LogTimedOut(int seconds);
}
