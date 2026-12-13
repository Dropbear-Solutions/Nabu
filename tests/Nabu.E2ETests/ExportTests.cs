using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;
using SkiaSharp;
using UglyToad.PdfPig;

namespace Nabu.E2ETests;

/// <summary>
/// Acceptance criterion 10 (EXP-01 to EXP-04, EXP-09): from the viewer, the PDF, the Word document, the web page, the
/// Markdown zip and the Nabu guide file download and open correctly, progress arrives over SignalR, and the blurred
/// region is blurred in every one. BRD-02: admins set the colour and footer text of exports on the settings page.
/// </summary>
public sealed partial class ExportTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private const string Title = "Requesting leave";

    /// <summary>The blurred region of the seeded screenshot: fine stripes that blurring destroys.</summary>
    private static readonly ImageRect Secret = new(60, 120, 320, 80);

    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Every_export_downloads_opens_and_keeps_the_blurred_region_blurred()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guideId = await SeedGuideAsync(server, TestAccount.Owner.Email);

        var socket = page.WaitForWebSocketAsync(new() { Predicate = ws => ws.Url.Contains("/hubs/exports", StringComparison.Ordinal) });
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");

        var pdf = await DownloadAsync(page, "PDF", $"{Title}.pdf");
        (await socket).Url.Should().StartWith(server.BaseUrl.Replace("https://", "wss://", StringComparison.Ordinal), "progress comes over SignalR");
        pdf.AsSpan().StartsWith("%PDF-"u8).Should().BeTrue();
        using (var document = PdfDocument.Open(pdf))
        {
            var text = string.Join(' ', document.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
            text.Should().Contain(Title).And.Contain("Click New request").And.Contain("Wait for the approval email.");
            var images = document.GetPages().SelectMany(p => p.GetImages()).ToList();
            images.Should().ContainSingle();
            images[0].TryGetPng(out var png).Should().BeTrue();
            AssertBlurred(png!);
        }

        var docx = await DownloadAsync(page, "Word (.docx)", $"{Title}.docx");
        using (var word = WordprocessingDocument.Open(new MemoryStream(docx), isEditable: false))
        {
            var main = word.MainDocumentPart!;
            main.Document!.Body!.InnerText.Should().Contain(Title).And.Contain("Click New request").And.Contain("Wait for the approval email.");
            using var image = new MemoryStream();
            await using (var stream = main.ImageParts.Single().GetStream())
            {
                await stream.CopyToAsync(image, TestContext.Current.CancellationToken);
            }

            AssertBlurred(image.ToArray());
        }

        // EXP-03: the page opens on its own, offline, with its screenshot inside it.
        var html = await DownloadAsync(page, "Web page (.html)", $"{Title}.html");
        var source = ImageSource().Match(Encoding.UTF8.GetString(html)).Groups[1].Value;
        AssertBlurred(Convert.FromBase64String(source[(source.IndexOf(',', StringComparison.Ordinal) + 1)..]));
        var saved = Path.Combine(Directory.CreateTempSubdirectory("nabu-e2e-html-").FullName, $"{Title}.html");
        await File.WriteAllBytesAsync(saved, html, TestContext.Current.CancellationToken);
        var offline = await _browser.Context.NewPageAsync();
        var requests = new List<string>();
        offline.Request += (_, request) =>
        {
            if (!request.Url.StartsWith("data:", StringComparison.Ordinal) && !request.Url.StartsWith("file:", StringComparison.Ordinal))
            {
                requests.Add(request.Url);
            }
        };
        await offline.GotoAsync(new Uri(saved).AbsoluteUri);
        await Assertions.Expect(offline.GetByRole(AriaRole.Heading, new() { Name = Title, Level = 1 })).ToBeVisibleAsync();
        (await offline.Locator("img").EvaluateAllAsync<int[]>("images => images.map(i => i.naturalWidth)")).Should().Equal(800);
        (await offline.GetByRole(AriaRole.Img, new() { Name = "Screenshot of step 1: Click New request" }).CountAsync()).Should().Be(1);
        requests.Should().BeEmpty("the page loads nothing from anywhere");
        await offline.CloseAsync();

        var markdown = await DownloadAsync(page, "Markdown (.zip)", $"{Title} (Markdown).zip");
        using (var zip = new ZipArchive(new MemoryStream(markdown), ZipArchiveMode.Read))
        {
            zip.Entries.Select(e => e.FullName).Should().Equal("guide.md", "images/step-001.png");
            var md = Read(zip, "guide.md");
            md.Should().StartWith($"# {Title}\n").And.Contain("Click **New request**").And.Contain("![Screenshot of step 1: Click New request](images/step-001.png)");
            AssertBlurred(ReadBytes(zip, "images/step-001.png"));
        }

        var native = await DownloadAsync(page, "Nabu guide file (.zip)", $"{Title}.nabu.zip");
        using (var zip = new ZipArchive(new MemoryStream(native), ZipArchiveMode.Read))
        {
            var json = JsonDocument.Parse(Read(zip, "guide.json")).RootElement;
            json.GetProperty("format").GetString().Should().Be("nabu.guide");
            json.GetProperty("guide").GetProperty("title").GetString().Should().Be(Title);
            var path = json.GetProperty("guide").GetProperty("steps")[0].GetProperty("image").GetProperty("path").GetString()!;
            AssertBlurred(ReadBytes(zip, path));
        }

        await Assertions.Expect(page.Locator("#export-list .export[data-status='Succeeded']")).ToHaveCountAsync(5);
        await Browser.CaptureAsync(page, "exports");
        if (Environment.GetEnvironmentVariable("NABU_E2E_SCREENSHOTS") is { Length: > 0 } folder)
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, "export.pdf"), pdf, TestContext.Current.CancellationToken);
        }

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task Admins_choose_the_colour_and_footer_text_of_exports_on_the_settings_page()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await page.GotoAsync($"{server.BaseUrl}/");
        await page.GotoAsync(page.Url.Split('?')[0].TrimEnd('/') + "/settings");

        var branding = page.Locator("#branding");
        await Assertions.Expect(branding.GetByRole(AriaRole.Heading, new() { Name = "Branding" })).ToBeVisibleAsync();
        var colour = branding.GetByLabel("Colour", new() { Exact = true });
        var picker = branding.GetByLabel("Pick the colour");

        // The picker and the text field show the same colour, whichever is changed.
        await picker.FillAsync("#8a2be2");
        await Assertions.Expect(colour).ToHaveValueAsync("#8a2be2");
        await colour.FillAsync("#0A0");
        await Assertions.Expect(picker).ToHaveValueAsync("#00aa00");
        await branding.GetByLabel("Footer text").FillAsync("Contoso Ltd. For internal use only.");
        await branding.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();

        await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Settings saved.");
        await Assertions.Expect(colour).ToHaveValueAsync("#00aa00");
        await Assertions.Expect(picker).ToHaveValueAsync("#00aa00");
        await Assertions.Expect(branding.GetByLabel("Footer text")).ToHaveValueAsync("Contoso Ltd. For internal use only.");
        new Uri(page.Url).Fragment.Should().Be("#branding", "the page comes back to the section that was saved");
        await Browser.CaptureAsync(page, "settings-branding");

        // Emptied again, so the other tests export in Nabu's own colours.
        await colour.FillAsync(string.Empty);
        await branding.GetByLabel("Footer text").FillAsync(string.Empty);
        await branding.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(page.Locator(".alert-success")).ToContainTextAsync("Settings saved.");
        await Assertions.Expect(colour).ToHaveValueAsync(string.Empty);
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task SHR10_print_opens_the_print_view_the_pdf_is_made_from_which_prints_itself_ADR_0080()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guideId = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guideId}");

        // The browser's print dialog would stop the test, so printing only leaves a mark on the page.
        var print = page.GetByRole(AriaRole.Link, new() { Name = "Print (opens in a new tab)" });
        await Assertions.Expect(print).ToBeVisibleAsync();
        await page.Context.AddInitScriptAsync("window.print = function () { document.documentElement.setAttribute('data-printed', 'true'); };");
        var view = await page.RunAndWaitForPopupAsync(() => print.ClickAsync());

        view.Url.Should().Be($"{server.BaseUrl}/guides/{guideId}/print?auto=1");
        await Assertions.Expect(view.Locator("html")).ToHaveAttributeAsync("data-printed", "true");
        await Assertions.Expect(view.Locator("h1")).ToHaveTextAsync(Title);
        await Assertions.Expect(view.Locator("ol.steps > li.step")).ToHaveCountAsync(2);
        await Assertions.Expect(view.Locator(".brand-footer")).ToContainTextAsync("Made with Nabu");
        var widths = await view.Locator("img").EvaluateAllAsync<int[]>("images => images.map(i => i.naturalWidth)");
        widths.Should().ContainSingle().Which.Should().BeGreaterThan(0, "the screenshot loads under the view's own policy");
        await view.CloseAsync();
        _browser.ConsoleErrors.Should().BeEmpty("the view's policy allows its style, its images and its script");
    }

    [GeneratedRegex("<img[^>]* src=\"([^\"]*)\"")]
    private static partial Regex ImageSource();

    /// <summary>Chooses a format from the Export menu and returns the file the browser downloads.</summary>
    private static async Task<byte[]> DownloadAsync(IPage page, string menuItem, string fileName)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "Export" }).ClickAsync();
        var download = await page.RunAndWaitForDownloadAsync(
            () => page.GetByRole(AriaRole.Button, new() { Name = menuItem, Exact = true }).ClickAsync(),
            new() { Timeout = 60_000 });
        download.SuggestedFilename.Should().Be(fileName);
        (await download.FailureAsync()).Should().BeNull();
        var path = await download.PathAsync();
        var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        await Assertions.Expect(page.Locator("#export-list .export", new() { HasText = fileName })).ToHaveAttributeAsync("data-status", "Succeeded");
        return bytes;
    }

    private static string Read(ZipArchive zip, string name) => Encoding.UTF8.GetString(ReadBytes(zip, name));

    private static byte[] ReadBytes(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>The stripes under the blur are gone: neighbouring pixels across the region barely differ.</summary>
    private static void AssertBlurred(byte[] png)
    {
        using var bitmap = SKBitmap.Decode(png);
        bitmap.Width.Should().Be(800);
        var y = Secret.Y + (Secret.Height / 2);
        var detail = Enumerable.Range(Secret.X + 1, Secret.Width - 1).Average(x => Math.Abs(bitmap.GetPixel(x, y).Red - bitmap.GetPixel(x - 1, y).Red));
        detail.Should().BeLessThan(10, "the blurred region must be blurred in every export (PRV-02)");
        var outside = Enumerable.Range(Secret.X + 1, Secret.Width - 1).Average(x => Math.Abs(bitmap.GetPixel(x, Secret.Bottom + 40).Red - bitmap.GetPixel(x - 1, Secret.Bottom + 40).Red));
        outside.Should().BeGreaterThan(100, "the stripes outside the blurred region are intact, so the check can see stripes");
    }

    /// <summary>White, with black and white stripes two pixels apart across the secret and below it.</summary>
    private static byte[] Screenshot()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(800, 500, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.White);
        for (var x = Secret.X; x < Secret.Right; x += 2)
        {
            for (var y = Secret.Y; y < Secret.Bottom + 80; y++)
            {
                bitmap.SetPixel(x, y, SKColors.Black);
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static async Task<Guid> SeedGuideAsync(NabuServer server, string ownerEmail)
    {
        var (owner, workspace) = await TestData.MemberAsync(server, ownerEmail);
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = DateTime.UtcNow;
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, TestContext.Current.CancellationToken);
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = Title, SourceDomain = "hr.example.com", CreatedUtc = now, UpdatedUtc = now };
        var image = await services.GetRequiredService<IImageProcessor>()
            .ProcessAsync(new MemoryStream(Screenshot()), new ImageProcessingOptions { Lossless = true }, TestContext.Current.CancellationToken);
        var key = await services.GetRequiredService<ContentStore>().StoreAsync(image.Data, "webp", TestContext.Current.CancellationToken);
        guide.Steps.Add(new Step
        {
            GuideId = guide.Id,
            SortOrder = 0,
            ActionType = StepActionType.Click,
            InstructionHtml = "<p>Click <strong>New request</strong></p>",
            InstructionText = "Click New request",
            ImageBlobKey = key,
            ImageWidth = image.Width,
            ImageHeight = image.Height,
            ViewJson = new StepView { Highlight = new ImageRect(500, 300, 160, 50), Blurs = [Secret] }.ToJson(),
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        guide.Steps.Add(new Step
        {
            GuideId = guide.Id,
            SortOrder = 1,
            ActionType = StepActionType.Manual,
            InstructionHtml = "<p>Wait for the approval email.</p>",
            InstructionText = "Wait for the approval email.",
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        var db = services.GetRequiredService<NabuDbContext>();
        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return guide.Id;
    }
}
