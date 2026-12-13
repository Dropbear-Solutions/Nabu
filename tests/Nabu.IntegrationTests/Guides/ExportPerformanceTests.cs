using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;
using Nabu.IntegrationTests.Infrastructure;
using SkiaSharp;
using UglyToad.PdfPig;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// NFR-05 (ADR 0061): a guide of 50 steps, each with a full-HD screenshot that has a blur and a highlight, prints to a
/// PDF in under 10 seconds, from asking for the export to its file being ready to download. Chromium is started by the
/// server's first PDF and kept running, so the time is measured after one export has warmed it, as it is in use. The
/// guide's images are prepared the way recording prepares them (GEN-01 renders every step's renditions).
/// It runs in <see cref="TimedCollection"/>, alone, as the time a person waits is measured on a server not busy with
/// other tests.
/// </summary>
[Collection(TimedCollection.Name)]
public sealed class ExportPerformanceTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private const int StepCount = 50;
    private const int Width = 1920;
    private const int Height = 1080;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_guide_of_fifty_steps_prints_to_pdf_in_under_ten_seconds()
    {
        var guideId = await CreateGuideOfFiftyStepsAsync();
        var ed = app.Browser(GuideFixture.Ed);
        await Exports.ExportAsync(app.Factory, ed.Client, () => ed.RequestExportAsync(app.Guide.Id, "Pdf"));

        var stopwatch = Stopwatch.StartNew();
        var (export, _, file) = await Exports.ExportAsync(app.Factory, ed.Client, () => ed.RequestExportAsync(guideId, "Pdf"));
        stopwatch.Stop();

        TestContext.Current.TestOutputHelper?.WriteLine($"NFR-05: {StepCount} steps printed in {stopwatch.Elapsed.TotalSeconds:F2} s ({file.Length / 1024} KB).");
        export.Status.Should().Be("Succeeded");
        Exports.PdfText(file).Should().Contain($"{StepCount} steps");
        using (var pdf = PdfDocument.Open(file))
        {
            pdf.GetPages().Sum(p => p.GetImages().Count()).Should().Be(StepCount, "every step's screenshot is printed");
        }

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        app.Factory.Logs.Lines.Count(l => l.Contains("started for PDF exports", StringComparison.Ordinal))
            .Should().Be(1, "Chromium is started by the first PDF and kept running for the next");
    }

    private async Task<Guid> CreateGuideOfFiftyStepsAsync()
    {
        var ownerId = await app.Factory.UserIdAsync(GuideFixture.Ed);
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NabuDbContext>();
        var images = services.GetRequiredService<IImageProcessor>();
        var store = services.GetRequiredService<ContentStore>();
        var workspaceId = await db.WorkspaceMembers.Where(m => m.UserId == ownerId).OrderBy(m => m.JoinedUtc).Select(m => m.WorkspaceId).FirstAsync(Ct);
        var now = DateTime.UtcNow;
        var guide = new Guide
        {
            WorkspaceId = workspaceId,
            OwnerId = ownerId,
            FolderId = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspaceId, ownerId, Ct),
            Title = "Setting up a new starter",
            CreatedUtc = now,
            UpdatedUtc = now,
            SourceDomain = "hr.example.com",
        };

        for (var i = 0; i < StepCount; i++)
        {
            var image = await images.ProcessAsync(new MemoryStream(Screenshot(i)), new ImageProcessingOptions { Lossless = true, MaxWidth = Width, MaxHeight = Height }, Ct);
            var view = new StepView { Highlight = new ImageRect(600, 400 + (i % 5 * 40), 240, 48), Blurs = [new ImageRect(1400, 120, 360, 40)] };
            guide.Steps.Add(new Step
            {
                GuideId = guide.Id,
                SortOrder = i,
                ActionType = StepActionType.Click,
                InstructionHtml = $"<p>Click <strong>Next</strong> on page {i + 1} of the starter form.</p>",
                InstructionText = $"Click Next on page {i + 1} of the starter form.",
                PageUrl = "https://hr.example.com/starters",
                PageTitle = "New starter",
                ImageBlobKey = await store.StoreAsync(image.Data, "webp", Ct),
                ImageWidth = image.Width,
                ImageHeight = image.Height,
                ViewJson = view.ToJson(),
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }

        db.Guides.Add(guide);
        await db.SaveChangesAsync(Ct);

        // As GEN-01 does when it generates a guide: every rendition of every step, ready before anyone asks.
        var media = services.GetRequiredService<GuideMediaService>();
        foreach (var step in guide.Steps)
        {
            foreach (var size in RenditionSizes.For(GuideMediaService.RenderedWidth(step)))
            {
                await media.EnsureRenditionAsync(step, size, Ct);
            }
        }

        return guide.Id;
    }

    /// <summary>A full-HD picture of a form, different for each step: a header, a menu, fields and lines of text.</summary>
    private static byte[] Screenshot(int seed)
    {
        var random = new Random(seed);
        using var bitmap = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        using (var fill = new SKPaint { IsAntialias = true })
        using (var font = new SKFont(SKTypeface.Default, 22))
        {
            canvas.Clear(SKColors.White);
            fill.Color = new SKColor(0x1f, 0x3a, 0x5f);
            canvas.DrawRect(0, 0, Width, 72, fill);
            fill.Color = new SKColor(0xf1, 0xf3, 0xf5);
            canvas.DrawRect(0, 72, 280, Height - 72, fill);
            for (var line = 0; line < 30; line++)
            {
                fill.Color = new SKColor((byte)random.Next(0, 90), (byte)random.Next(0, 90), (byte)random.Next(0, 90));
                var words = string.Join(' ', Enumerable.Range(0, random.Next(4, 12)).Select(_ => new string((char)('a' + random.Next(26)), random.Next(2, 9))));
                canvas.DrawText(words, 320, 120 + (line * 31), SKTextAlign.Left, font, fill);
            }

            for (var field = 0; field < 6; field++)
            {
                fill.Color = new SKColor((byte)random.Next(150, 230), (byte)random.Next(150, 230), (byte)random.Next(150, 230));
                canvas.DrawRoundRect(1100, 160 + (field * 120), 700, 64, 8, 8, fill);
            }
        }

        using var encoded = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }
}

/// <summary>
/// NFR-05 (ADR 0061 amended): on a server that runs background jobs, Chromium is started with the server, so not even
/// the first PDF after a start waits for it; with <c>Export:StartChromiumAtStartup</c> off, the first PDF starts it.
/// </summary>
[Collection(TimedCollection.Name)]
public sealed class ChromiumWarmUpTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Chromium_starts_with_a_server_that_runs_jobs_and_not_when_turned_off()
    {
        await using (var warm = new NabuAppFactory(sql.NewDatabaseConnectionString()))
        {
            warm.Settings["Jobs:WorkerEnabled"] = "true";
            var chromium = warm.Services.GetRequiredService<Nabu.Infrastructure.Exports.ChromiumHost>();
            var waited = Stopwatch.StartNew();
            while (!chromium.IsRunning && waited.Elapsed < TimeSpan.FromSeconds(90))
            {
                await Task.Delay(250, TestContext.Current.CancellationToken);
            }

            chromium.IsRunning.Should().BeTrue("the server starts Chromium a few seconds after it starts");
            warm.Logs.Lines.Count(l => l.Contains("started for PDF exports", StringComparison.Ordinal)).Should().Be(1);
        }

        await using var cold = new NabuAppFactory(sql.NewDatabaseConnectionString());
        cold.Settings["Jobs:WorkerEnabled"] = "true";
        cold.Settings["Export:StartChromiumAtStartup"] = "false";
        var notStarted = cold.Services.GetRequiredService<Nabu.Infrastructure.Exports.ChromiumHost>();
        await Task.Delay(Nabu.Infrastructure.Exports.ChromiumWarmUp.Delay + TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        notStarted.IsRunning.Should().BeFalse();
    }
}
