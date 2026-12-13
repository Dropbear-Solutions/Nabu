using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.E2ETests.Infrastructure;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Permissions;
using Nabu.Infrastructure.Storage;
using SkiaSharp;

namespace Nabu.E2ETests;

/// <summary>
/// Acceptance criterion 7 (EDT-01 to EDT-05, IMG-01 to IMG-03, PRV-02, NFR-14): in the editor a person edits text,
/// reorders, deletes (and undoes a delete), adds a manual step with an uploaded image, crops, blurs and moves the
/// highlight; a reload shows every change was saved, and readers get the result.
/// </summary>
public sealed class EditorTests(ServerFixture fixture) : IClassFixture<ServerFixture>, IAsyncLifetime
{
    private const int ImageWidth = 1000;
    private const int ImageHeight = 600;
    private static readonly ImageRect Highlight = new(600, 400, 160, 60);

    private Browser _browser = null!;

    public async ValueTask InitializeAsync() => _browser = await Browser.LaunchAsync(withExtension: false);

    public async ValueTask DisposeAsync() => await _browser.DisposeAsync();

    [Fact]
    public async Task Every_kind_of_edit_is_saved_and_survives_a_reload()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        // Images load lazily; the first one is on screen, so it loads straight away.
        await Images.ExpectWidthAsync(Card(page, guide.Steps[0]).Locator("img.step-original"), ImageWidth);
        await Images.ExpectProportionsAsync(Card(page, guide.Steps[0]).Locator("img.step-original"), ImageWidth, ImageHeight);
        await Browser.CaptureAsync(page, "editor-opened");

        // EDT-04: the title.
        await page.GetByLabel("Title", new() { Exact = true }).FillAsync("Filing an expense claim");

        // EDT-01: rich text, with bold from the keyboard.
        var first = Card(page, guide.Steps[0]);
        await first.Locator(".ql-editor").ClickAsync();
        await page.Keyboard.PressAsync("ControlOrMeta+A");
        await page.Keyboard.TypeAsync("Click ");
        await page.Keyboard.PressAsync("ControlOrMeta+B");
        await page.Keyboard.TypeAsync("New claim");
        await page.Keyboard.PressAsync("ControlOrMeta+B");
        await page.Keyboard.TypeAsync(" in the menu");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // EDT-02: drag the third step above the second.
        await DragAboveAsync(page, Card(page, guide.Steps[2]), Card(page, guide.Steps[1]));
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], guide.Steps[2], guide.Steps[1], guide.Steps[3]);
        await Assertions.Expect(Card(page, guide.Steps[2]).Locator(".step-number")).ToHaveTextAsync("2");

        // EDT-02: delete with an undo toast; undo brings the step back where it was...
        await Card(page, guide.Steps[1]).GetByRole(AriaRole.Button, new() { Name = "Delete step" }).ClickAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(3);
        await page.GetByRole(AriaRole.Button, new() { Name = "Undo" }).ClickAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], guide.Steps[2], guide.Steps[1], guide.Steps[3]);

        // ...and a delete that is not undone sticks.
        await Card(page, guide.Steps[3]).GetByRole(AriaRole.Button, new() { Name = "Delete step" }).ClickAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(3);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // EDT-03: a manual step with an uploaded image.
        await page.GetByRole(AriaRole.Button, new() { Name = "Add step" }).ClickAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        var added = page.Locator(".step-card").Last;
        await Assertions.Expect(added.Locator(".ql-editor")).ToBeFocusedAsync();
        await page.Keyboard.TypeAsync("Check the total before you submit");
        await added.Locator("input.step-file").SetInputFilesAsync(new FilePayload { Name = "total.png", MimeType = "image/png", Buffer = TestData.Screenshot(SKColors.SeaGreen, 640, 360) });
        await Assertions.Expect(added.Locator(".step-figure")).ToBeVisibleAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        var addedId = await added.GetAttributeAsync("data-step-id");

        // IMG-01 to IMG-03 and PRV-02: move the highlight, crop and blur in the image editor.
        await first.GetByRole(AriaRole.Button, new() { Name = "Edit image" }).ClickAsync();
        var modal = page.Locator("#image-editor");
        await Assertions.Expect(modal).ToHaveAttributeAsync("data-ready", "true");
        var canvas = await modal.Locator(".canvas-container").BoundingBoxAsync();
        var scale = canvas!.Width / ImageWidth;
        var from = (X: canvas.X + ((Highlight.X + (Highlight.Width / 2)) * scale), Y: canvas.Y + ((Highlight.Y + (Highlight.Height / 2)) * scale));
        await page.Mouse.MoveAsync(from.X, from.Y);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(from.X + (100 * scale), from.Y - (50 * scale), new() { Steps = 10 });
        await page.Mouse.UpAsync();
        await modal.Locator("label[for='ie-crop']").ClickAsync();
        await modal.GetByRole(AriaRole.Button, new() { Name = "Add blur" }).ClickAsync();
        await Browser.CaptureAsync(page, "editor-image-modal");
        await modal.GetByRole(AriaRole.Button, new() { Name = "Apply" }).ClickAsync();
        await Assertions.Expect(modal).ToBeHiddenAsync();
        await Assertions.Expect(first.Locator(".step-layer-blur")).ToHaveCountAsync(1);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await Browser.CaptureAsync(page, "editor-edited");

        // Acceptance 7: a reload shows every change was saved.
        await page.ReloadAsync();
        await Assertions.Expect(page.GetByLabel("Title", new() { Exact = true })).ToHaveValueAsync("Filing an expense claim");
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], guide.Steps[2], guide.Steps[1], Guid.Parse(addedId!));
        await Assertions.Expect(page.Locator(".step-number")).ToHaveTextAsync(["1", "2", "3", "4"]);
        (await first.Locator(".ql-editor").InnerHTMLAsync()).Should().Be("<p>Click <strong>New claim</strong> in the menu</p>");
        await Assertions.Expect(page.Locator(".step-card").Last.Locator(".ql-editor")).ToHaveTextAsync("Check the total before you submit");
        await Images.ExpectWidthAsync(page.Locator(".step-card").Last.Locator("img.step-original"), 640);
        await Assertions.Expect(page.GetByText("Close the window")).ToHaveCountAsync(0);

        var view = (await EditorDataAsync(page)).GetProperty("steps")[0].GetProperty("view");
        Rect(view.GetProperty("highlight")).Should().BeEquivalentTo(new { X = 700, Y = 350, Width = 160, Height = 60 }, o => o.Using<int>(c => c.Subject.Should().BeCloseTo(c.Expectation, 3u)).WhenTypeIs<int>());
        Rect(view.GetProperty("crop")).Should().Be(new ImageRect(100, 60, 800, 480));
        await Images.ExpectProportionsAsync(first.Locator("img.step-original"), ImageWidth, ImageHeight);
        view.GetProperty("blurs").EnumerateArray().Select(Rect).Should().Equal(new ImageRect(375, 276, 250, 48));
        await Assertions.Expect(first.Locator(".step-layer-highlight")).ToHaveCountAsync(1);
        await Assertions.Expect(first.Locator(".step-layer-blur")).ToHaveCountAsync(1);

        // Readers get the crop (zoomed to the width of the guide), with the blur baked in.
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}");
        await Assertions.Expect(page.Locator("ol.guide-steps > li")).ToHaveCountAsync(4);
        var image = page.Locator("img.step-image").First;
        await image.ScrollIntoViewIfNeededAsync();

        // With srcset (NFR-04) naturalWidth is the layout width, so measure the picture the browser chose: the 800 px
        // crop, not the 1000 px original.
        await image.EvaluateAsync("img => img.decode()");
        (await image.EvaluateAsync<int>("async img => (await createImageBitmap(await (await fetch(img.currentSrc)).blob())).width")).Should().Be(800);
        await Assertions.Expect(image).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("is-zoomed"));
        await Assertions.Expect(page.Locator("#step-1 .step-text strong")).ToHaveTextAsync("New claim");
        await Browser.CaptureAsync(page, "editor-result-in-viewer");

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// IMG-04 to IMG-07 and A11Y-04 (ADR 0055): a person adds an arrow in a colour of the palette, a text label, two
    /// numbered badges (the second in the high-contrast preset, large), a spotlight, a freehand stroke, a rectangle, an
    /// ellipse and a line, and removes a rectangle added by mistake. The annotations are saved as layers over the
    /// unchanged screenshot, are still editable after a reload, and the image readers get has every kind drawn just as
    /// the editor drew it.
    /// </summary>
    [Fact]
    public async Task Annotations_are_layers_that_stay_editable_and_readers_see_what_the_editor_drew()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        var stepId = guide.Steps[2]; // no highlight: the reader's image is the screenshot and its annotations
        var screenshot = await ImageKeyAsync(server, stepId);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Card(page, stepId).GetByRole(AriaRole.Button, new() { Name = "Edit image" }).ClickAsync();
        var modal = page.Locator("#image-editor");
        await Assertions.Expect(modal).ToHaveAttributeAsync("data-ready", "true");
        var tools = modal.GetByRole(AriaRole.Toolbar, new() { Name = "Annotate" });
        ILocator Colour(string name) => modal.GetByRole(AriaRole.Radio, new() { Name = name, Exact = true });

        // IMG-07: a colour of the palette, for what is added next; the colours are a radio group, one stop for Tab,
        // in which the arrow keys move.
        await Assertions.Expect(Colour("Orange")).ToHaveAttributeAsync("aria-checked", "true");
        await Assertions.Expect(modal.Locator("#ie-colours [tabindex='0']")).ToHaveCountAsync(1);
        await Colour("Orange").FocusAsync();
        await page.Keyboard.PressAsync("ArrowRight");
        await Assertions.Expect(Colour("Red")).ToHaveAttributeAsync("aria-checked", "true");
        await Assertions.Expect(Colour("Red")).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("ArrowRight");
        await Assertions.Expect(Colour("Blue")).ToHaveAttributeAsync("aria-checked", "true");
        await Assertions.Expect(Colour("Orange")).ToHaveAttributeAsync("aria-checked", "false");
        await Assertions.Expect(Colour("Blue")).ToHaveAttributeAsync("tabindex", "0");
        await tools.GetByRole(AriaRole.Button, new() { Name = "Add an arrow" }).ClickAsync();

        // IMG-05: a text label, typed in the box that shows while it is selected...
        await tools.GetByRole(AriaRole.Button, new() { Name = "Add a text label" }).ClickAsync();
        var text = modal.GetByLabel("Label text", new() { Exact = true });
        await Assertions.Expect(text).ToBeFocusedAsync();
        await text.FillAsync("Check the total");

        // ...and numbered badges, which count on.
        var number = modal.GetByLabel("Badge number", new() { Exact = true });
        await tools.GetByRole(AriaRole.Button, new() { Name = "Add a numbered badge" }).ClickAsync();
        await Assertions.Expect(number).ToHaveValueAsync("1");
        await Assertions.Expect(text).ToBeHiddenAsync();

        // The first badge is dragged off the label, where it is added, so that the comparison below sees all of it.
        var at = await CanvasPointsAsync(modal);
        var (badgeX, badgeY) = at(540, 340);
        var (asideX, asideY) = at(900, 300);
        await page.Mouse.MoveAsync(badgeX, badgeY);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(asideX, asideY, new() { Steps = 10 });
        await page.Mouse.UpAsync();
        await tools.GetByRole(AriaRole.Button, new() { Name = "Add a numbered badge" }).ClickAsync();
        await Assertions.Expect(number).ToHaveValueAsync("2");

        // A11Y-04: the high-contrast preset turns on the halo; the size is one of three.
        var highContrast = modal.GetByLabel("High contrast", new() { Exact = true });
        await Assertions.Expect(highContrast).Not.ToBeCheckedAsync();
        await Colour("Yellow, high contrast").ClickAsync();
        await Assertions.Expect(highContrast).ToBeCheckedAsync();
        await modal.GetByLabel("Size", new() { Exact = true }).SelectOptionAsync("Large");

        // IMG-06: a spotlight dims everything around it.
        await tools.GetByRole(AriaRole.Button, new() { Name = "Add a spotlight" }).ClickAsync();

        // IMG-04: a freehand stroke with the pointer; the tool turns itself off when the stroke ends.
        var freehand = tools.GetByRole(AriaRole.Button, new() { Name = "Draw freehand" });
        await freehand.ClickAsync();
        await Assertions.Expect(freehand).ToHaveAttributeAsync("aria-pressed", "true");
        var start = at(100, 460);
        await page.Mouse.MoveAsync(start.X, start.Y);
        await page.Mouse.DownAsync();
        foreach (var (x, y) in new[] { at(160, 520), at(240, 470), at(300, 540) })
        {
            await page.Mouse.MoveAsync(x, y, new() { Steps = 8 });
        }

        await page.Mouse.UpAsync();
        await Assertions.Expect(freehand).ToHaveAttributeAsync("aria-pressed", "false");

        // IMG-04: a rectangle, an ellipse and a line, each dragged from the middle, where it is added, to a free part of
        // the screenshot. The rectangle keeps the high-contrast yellow; the ellipse and the line get colours and sizes of
        // their own.
        async Task AddAndDragAsync(string button, (float X, float Y) from, (float X, float Y) to)
        {
            await tools.GetByRole(AriaRole.Button, new() { Name = button }).ClickAsync();
            var (fromX, fromY) = at(from.X, from.Y);
            var (toX, toY) = at(to.X, to.Y);
            await page.Mouse.MoveAsync(fromX, fromY);
            await page.Mouse.DownAsync();
            await page.Mouse.MoveAsync(toX, toY, new() { Steps = 10 });
            await page.Mouse.UpAsync();
        }

        await AddAndDragAsync("Add a rectangle", (520, 320), (200, 110));
        await AddAndDragAsync("Add an ellipse", (540, 340), (800, 110));
        await Colour("Green").ClickAsync();
        await highContrast.UncheckAsync();
        await modal.GetByLabel("Size", new() { Exact = true }).SelectOptionAsync("Medium");
        await AddAndDragAsync("Add a line", (500, 390), (880, 530));
        await Colour("Purple").ClickAsync();
        await modal.GetByLabel("Size", new() { Exact = true }).SelectOptionAsync("Small");

        // A rectangle added by mistake, removed again.
        var remove = modal.GetByRole(AriaRole.Button, new() { Name = "Remove annotation" });
        await tools.GetByRole(AriaRole.Button, new() { Name = "Add a rectangle" }).ClickAsync();
        await remove.ClickAsync();
        await Assertions.Expect(remove).ToBeDisabledAsync();
        await Browser.CaptureAsync(page, "editor-annotations");
        await modal.GetByRole(AriaRole.Button, new() { Name = "Apply" }).ClickAsync();
        await Assertions.Expect(modal).ToBeHiddenAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // Layers: the screenshot itself is unchanged, and a reload brings every annotation back, on the step's card too.
        (await ImageKeyAsync(server, stepId)).Should().Be(screenshot);
        await page.ReloadAsync();
        await Assertions.Expect(Card(page, stepId).Locator("canvas.step-layer-annotations")).ToHaveAttributeAsync("data-drawn", "true");
        await Assertions.Expect(Card(page, guide.Steps[0]).Locator("canvas.step-layer-annotations")).ToHaveCountAsync(0);
        await Card(page, stepId).ScrollIntoViewIfNeededAsync();
        await Browser.CaptureAsync(page, "editor-annotations-on-card");
        var view = (await EditorDataAsync(page)).GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == stepId).GetProperty("view");
        view.GetProperty("version").GetInt32().Should().Be(StepView.CurrentVersion);
        var annotations = view.GetProperty("annotations").EnumerateArray().ToList();
        annotations.Select(a => a.GetProperty("kind").GetString()).Should().Equal("Spotlight", "Arrow", "Text", "Badge", "Badge", "Freehand", "Rectangle", "Ellipse", "Line");
        annotations[1].GetProperty("color").GetString().Should().Be("#2563EB");
        annotations.Skip(6).Select(a => (a.GetProperty("color").GetString(), a.GetProperty("size").GetString(), a.GetProperty("highContrast").GetBoolean()))
            .Should().Equal(("#FFD60A", "Large", true), ("#16A34A", "Medium", false), ("#9333EA", "Small", false));
        var near = new Func<int, int, bool>((actual, expected) => Math.Abs(actual - expected) <= 3);
        var box = Rect(annotations[6].GetProperty("box"));
        (near(box.X, 100) && near(box.Y, 65) && box.Width == 200 && box.Height == 90).Should().BeTrue($"the rectangle was dragged to (100, 65), not {box}");
        box = Rect(annotations[7].GetProperty("box"));
        (near(box.X, 700) && near(box.Y, 65) && box.Width == 200 && box.Height == 90).Should().BeTrue($"the ellipse was dragged to (700, 65), not {box}");
        var line = annotations[8].GetProperty("points").EnumerateArray().Select(p => (X: p.GetProperty("x").GetInt32(), Y: p.GetProperty("y").GetInt32())).ToList();
        (line.Count == 2 && near(line[0].X, 820) && near(line[0].Y, 560) && near(line[1].X, 940) && near(line[1].Y, 500)).Should().BeTrue($"the line was dragged to (820, 560)–(940, 500), not {string.Join(' ', line)}");
        annotations[2].GetProperty("text").GetString().Should().Be("Check the total");
        annotations.Where(a => a.GetProperty("kind").GetString() == "Badge").Select(a => a.GetProperty("number").GetInt32()).Should().Equal(1, 2);
        annotations[4].GetProperty("color").GetString().Should().Be("#FFD60A");
        annotations[4].GetProperty("highContrast").GetBoolean().Should().BeTrue();
        annotations[4].GetProperty("size").GetString().Should().Be("Large");
        // The stroke is simplified as it ends: its corners stay (within the pointer's rounding), straight runs do not.
        var stroke = annotations[5].GetProperty("points").EnumerateArray().Select(p => (X: p.GetProperty("x").GetInt32(), Y: p.GetProperty("y").GetInt32())).ToList();
        TestContext.Current.TestOutputHelper?.WriteLine($"Freehand: {string.Join(' ', stroke)}");
        stroke.Should().HaveCountGreaterThanOrEqualTo(4).And.HaveCountLessThan(16);
        foreach (var (x, y) in new[] { (100, 460), (160, 520), (240, 470), (300, 540) })
        {
            stroke.Should().Contain(p => Math.Abs(p.X - x) <= 2 && Math.Abs(p.Y - y) <= 2, $"the stroke passes through ({x}, {y})");
        }

        // Still editable: selecting the label on the canvas shows its text again.
        await Card(page, stepId).GetByRole(AriaRole.Button, new() { Name = "Edit image" }).ClickAsync();
        await Assertions.Expect(modal).ToHaveAttributeAsync("data-ready", "true");
        var label = annotations[2].GetProperty("box");
        at = await CanvasPointsAsync(modal);
        var inside = at(label.GetProperty("x").GetInt32() + 120, label.GetProperty("y").GetInt32() + 10);
        await page.Mouse.ClickAsync(inside.X, inside.Y);
        await Assertions.Expect(text).ToBeVisibleAsync();
        await Assertions.Expect(text).ToHaveValueAsync("Check the total");
        await Assertions.Expect(remove).ToBeEnabledAsync();
        await modal.Locator(".modal-footer").GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await Assertions.Expect(modal).ToBeHiddenAsync();

        // ADR 0055: what the server drew for readers is what the editor's painter draws, pixel for pixel but for the
        // anti-aliasing of edges and glyphs. Both images are lossless; the annotations themselves change most pixels.
        var comparison = await page.EvaluateAsync<JsonElement>(CompareScript, new { guideId = guide.Id.ToString(), stepId = stepId.ToString() });
        TestContext.Current.TestOutputHelper?.WriteLine(comparison.GetRawText());
        comparison.GetProperty("width").GetInt32().Should().Be(ImageWidth);
        comparison.GetProperty("height").GetInt32().Should().Be(ImageHeight);
        comparison.GetProperty("annotated").GetProperty("far").GetDouble().Should().BeGreaterThan(0.5, "the spotlight dims most of the screenshot");
        comparison.GetProperty("drawn").GetProperty("far").GetDouble().Should().BeLessThan(0.002, "the editor and the server draw the same annotations");
        comparison.GetProperty("drawn").GetProperty("mean").GetDouble().Should().BeLessThan(0.5);

        // Each kind on its own, around where it is: a thin line is too small a part of the whole image to show there.
        var kinds = comparison.GetProperty("kinds").EnumerateArray().ToList();
        kinds.Select(k => k.GetProperty("kind").GetString()).Distinct().Should().BeEquivalentTo(Enum.GetNames<AnnotationKind>(), "the comparison covers every kind of annotation");
        foreach (var kind in kinds)
        {
            // Lines and shapes match but for a few edge pixels. Chrome's canvas and SkiaSharp set the glyphs of labels
            // and badges with their own hinting and gamma, so their edges differ more, but a label or badge left out,
            // moved or in another colour mismatches far more than that.
            var name = kind.GetProperty("kind").GetString();
            var glyphs = name is nameof(AnnotationKind.Text) or nameof(AnnotationKind.Badge);
            kind.GetProperty("own").GetInt32().Should().BeGreaterThan(150, $"the {name} shows on the screenshot");
            kind.GetProperty("mismatch").GetDouble().Should().BeLessThan(glyphs ? 0.3 : 0.05, $"the editor and the server draw the {name} alike");
        }

        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}");
        var annotated = page.Locator("img.step-image").Nth(1);
        await annotated.ScrollIntoViewIfNeededAsync();
        await annotated.EvaluateAsync("img => img.decode()");
        await Browser.CaptureAsync(page, "editor-annotations-in-viewer");

        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// EDT-06 and EDT-13 (ADR 0056): an edit of a step's text, a move made with the keyboard, a delete and a nudge of the
    /// highlight with the arrow keys are undone newest first, with the keyboard and the Undo button, and redone; what
    /// undo and redo did is saved, so a reload shows it.
    /// </summary>
    [Fact]
    public async Task Undo_and_redo_reverse_and_replay_changes_and_save_them()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        var undo = page.Locator("#undo");
        var redo = page.Locator("#redo");
        await Assertions.Expect(undo).ToBeDisabledAsync();
        await Assertions.Expect(redo).ToBeDisabledAsync();

        // A visit to a text box is one action.
        var first = Card(page, guide.Steps[0]);
        await first.Locator(".ql-editor").ClickAsync();
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.TypeAsync(" at once");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Edit step 1");

        // EDT-13: Alt+↑ moves the step the focus is in; the focus stays with it.
        var submit = Card(page, guide.Steps[2]);
        await submit.GetByRole(AriaRole.Button, new() { Name = "Duplicate step" }).FocusAsync();
        await page.Keyboard.PressAsync("Alt+ArrowUp");
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], guide.Steps[2], guide.Steps[1], guide.Steps[3]);
        await Assertions.Expect(submit.GetByRole(AriaRole.Button, new() { Name = "Duplicate step" })).ToBeFocusedAsync();
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Move step 3");

        // A nudge of the highlight with the arrow keys, in the image editor.
        await first.GetByRole(AriaRole.Button, new() { Name = "Edit image" }).ClickAsync();
        var modal = page.Locator("#image-editor");
        await Assertions.Expect(modal).ToHaveAttributeAsync("data-ready", "true");
        var at = await CanvasPointsAsync(modal);
        var centre = at(Highlight.X + (Highlight.Width / 2), Highlight.Y + (Highlight.Height / 2));
        await page.Mouse.ClickAsync(centre.X, centre.Y);
        await Assertions.Expect(modal.Locator(".upper-canvas")).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("ArrowRight");
        await page.Keyboard.PressAsync("ArrowRight");
        await page.Keyboard.PressAsync("ArrowRight");
        await page.Keyboard.PressAsync("Shift+ArrowDown");
        await modal.GetByRole(AriaRole.Button, new() { Name = "Apply" }).ClickAsync();
        await Assertions.Expect(modal).ToBeHiddenAsync();
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Edit the image of step 1");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        Rect((await GuideViewAsync(page, guide.Steps[0])).GetProperty("highlight")).Should().Be(Highlight with { X = Highlight.X + 3, Y = Highlight.Y + 10 });

        // A delete (the last step), then undo with the keyboard and the button, newest first.
        await Card(page, guide.Steps[3]).GetByRole(AriaRole.Button, new() { Name = "Delete step" }).ClickAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(3);
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Delete step 4");
        await Assertions.Expect(page.GetByText("Step 4 deleted.")).ToBeVisibleAsync();
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        await Assertions.Expect(page.Locator("#history-announcer")).ToHaveTextAsync("Undone: Delete step 4");
        await Assertions.Expect(page.GetByText("Step 4 deleted.")).ToBeHiddenAsync();
        await undo.ClickAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        Rect((await GuideViewAsync(page, guide.Steps[0])).GetProperty("highlight")).Should().Be(Highlight);
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], guide.Steps[1], guide.Steps[2], guide.Steps[3]);
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(first.Locator(".ql-editor")).ToHaveTextAsync("Click New expense");
        await Assertions.Expect(undo).ToBeDisabledAsync();
        await Assertions.Expect(redo).ToHaveAttributeAsync("aria-label", "Redo: Edit step 1");

        // Redo replays them in order: the text, then the move.
        await page.Locator("body").PressAsync("Control+Shift+z");
        await Assertions.Expect(first.Locator(".ql-editor")).ToHaveTextAsync("Click New expense at once");
        await page.Locator("body").PressAsync("Control+y");
        await Assertions.Expect(redo).ToHaveAttributeAsync("aria-label", "Redo: Edit the image of step 1");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // EDT-13: ? lists the shortcuts.
        await page.Locator("body").PressAsync("?");
        var shortcuts = page.GetByRole(AriaRole.Dialog, new() { Name = "Keyboard shortcuts" });
        await Assertions.Expect(shortcuts).ToBeVisibleAsync();
        await Assertions.Expect(shortcuts.GetByRole(AriaRole.Cell, new() { Name = "Move the step up or down" })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#shortcuts-dialog")).ToBeFocusedAsync();
        await Browser.CaptureAsync(page, "editor-shortcuts");
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(shortcuts).ToBeHiddenAsync();

        // What undo and redo did was saved.
        await page.ReloadAsync();
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], guide.Steps[2], guide.Steps[1], guide.Steps[3]);
        await Assertions.Expect(Card(page, guide.Steps[0]).Locator(".ql-editor")).ToHaveTextAsync("Click New expense at once");
        Rect((await GuideViewAsync(page, guide.Steps[0])).GetProperty("highlight")).Should().Be(Highlight);
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// EDT-07 and EDT-08 (ADR 0033): a person adds a callout and a section heading from the rows' menus, picks the
    /// callout's style, moves the heading with its steps (and undoes that), and readers see the heading and the
    /// labelled callout, with the steps numbered straight through.
    /// </summary>
    [Fact]
    public async Task Callouts_and_headings_are_added_moved_with_their_steps_and_shown_to_readers()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);

        // A callout below step 1: a tip at first, made a warning.
        await Card(page, guide.Steps[0]).GetByRole(AriaRole.Button, new() { Name = "More actions" }).ClickAsync();
        await Card(page, guide.Steps[0]).GetByRole(AriaRole.Button, new() { Name = "Add callout below" }).ClickAsync();
        var callout = page.Locator(".callout-card");
        await Assertions.Expect(callout.Locator(".ql-editor")).ToBeFocusedAsync();
        await page.Keyboard.TypeAsync("Keep the receipt until the claim is paid.");
        var style = callout.GetByRole(AriaRole.Combobox, new() { Name = "Callout style" });
        await Assertions.Expect(style).ToHaveValueAsync("Tip");
        await style.SelectOptionAsync("Warning");
        await Assertions.Expect(callout).ToHaveAttributeAsync("data-callout-style", "Warning");

        // A heading below step 2, named in place.
        await Card(page, guide.Steps[1]).GetByRole(AriaRole.Button, new() { Name = "More actions" }).ClickAsync();
        await Card(page, guide.Steps[1]).GetByRole(AriaRole.Button, new() { Name = "Add section heading below" }).ClickAsync();
        var heading = page.Locator(".section-card");
        await Assertions.Expect(heading.Locator("input.section-title")).ToBeFocusedAsync();
        await page.Keyboard.TypeAsync("Submitting");
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await Assertions.Expect(page.Locator(".step-card:not(.section-card):not(.callout-card) .step-number")).ToHaveTextAsync(["1", "2", "3", "4"]);
        var calloutId = Guid.Parse((await callout.GetAttributeAsync("data-step-id"))!);
        var headingId = Guid.Parse((await heading.GetAttributeAsync("data-step-id"))!);
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], calloutId, guide.Steps[1], headingId, guide.Steps[2], guide.Steps[3]);

        // EDT-08: the heading moves with its steps, past the rows before it; Undo puts the group back.
        await heading.GetByRole(AriaRole.Button, new() { Name = "More actions" }).ClickAsync();
        await heading.GetByRole(AriaRole.Button, new() { Name = "Move up with its steps" }).ClickAsync();
        (await StepIdsAsync(page)).Should().Equal(headingId, guide.Steps[2], guide.Steps[3], guide.Steps[0], calloutId, guide.Steps[1]);
        await Assertions.Expect(page.Locator("#undo")).ToHaveAttributeAsync("aria-label", "Undo: Move section with its steps");
        await page.Locator("body").PressAsync("Control+z");
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], calloutId, guide.Steps[1], headingId, guide.Steps[2], guide.Steps[3]);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await Browser.CaptureAsync(page, "editor-callout-and-heading");

        // Saved: a reload has the rows, the style and the title.
        await page.ReloadAsync();
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], calloutId, guide.Steps[1], headingId, guide.Steps[2], guide.Steps[3]);
        await Assertions.Expect(page.Locator(".callout-card .callout-style")).ToHaveValueAsync("Warning");
        await Assertions.Expect(page.Locator(".section-card input.section-title")).ToHaveValueAsync("Submitting");

        // Readers: the heading, and the callout as a labelled note between the lists; steps numbered 1 to 4.
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}");
        await Assertions.Expect(page.Locator("h2.guide-section")).ToHaveTextAsync("Submitting");
        var note = page.GetByRole(AriaRole.Note);
        await Assertions.Expect(note).ToHaveCountAsync(1);
        await Assertions.Expect(note.Locator(".guide-callout-label")).ToHaveTextAsync("Warning");
        await Assertions.Expect(note).ToContainTextAsync("Keep the receipt until the claim is paid.");
        await Assertions.Expect(page.Locator("ol.guide-steps > li .step-number")).ToHaveTextAsync(["1", "2", "3", "4"]);
        await Browser.CaptureAsync(page, "viewer-callout-and-heading");
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// EDT-07 (ADR 0077): callouts inside a step's text. With the callout picker of the text's toolbar a person makes the
    /// line a tip, a note, a warning or a danger; Enter goes on in the callout, and Enter on its empty line ends it, as
    /// it ends a list. Saved, a reload brings each callout back with its style and text, and readers see each one
    /// labelled with its style.
    /// </summary>
    [Fact]
    public async Task EDT07_callouts_in_a_step_s_text_are_picked_ended_with_Enter_and_shown_to_readers()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        var text = Card(page, guide.Steps[1]).Locator(".ql-editor");
        var picker = Card(page, guide.Steps[1]).Locator(".ql-picker.ql-callout");
        var label = picker.Locator(".ql-picker-label");
        (string Style, string Name, string Words)[] callouts =
        [
            ("tip", "Tip", "Keep the receipt until the claim is paid."),
            ("note", "Note", "Claims are checked within a day."),
            ("warning", "Warning", "Claims over 500 need a manager."),
            ("danger", "Danger", "Never send a card number."),
        ];

        // A new line after the text, then each style in turn.
        await text.ClickAsync();
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.PressAsync("Enter");
        foreach (var (style, name, words) in callouts)
        {
            await Assertions.Expect(label).ToHaveAttributeAsync("aria-label", "Callout");
            await label.ClickAsync();
            await picker.GetByRole(AriaRole.Button, new() { Name = name, Exact = true }).ClickAsync();
            await Assertions.Expect(label).ToHaveAttributeAsync("aria-label", $"Callout: {name}");
            await Assertions.Expect(text).ToBeFocusedAsync();
            await page.Keyboard.TypeAsync(words);

            // Enter: a second line of the callout. Enter on that empty line: the callout ends there.
            var lines = text.Locator($".nabu-callout[data-callout='{style}']");
            await page.Keyboard.PressAsync("Enter");
            await Assertions.Expect(lines).ToHaveCountAsync(2);
            await page.Keyboard.PressAsync("Enter");
            await Assertions.Expect(lines).ToHaveTextAsync([words]);
            await Assertions.Expect(label).ToHaveAttributeAsync("aria-label", "Callout");
        }

        await page.Keyboard.TypeAsync("Then close the window.");
        await Browser.CaptureAsync(page, "editor-callouts-in-text");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await StepHtmlAsync(page, guide.Steps[1])).Should().Be(
            "<p>Wait for the receipt to upload.</p>"
            + string.Concat(callouts.Select(c => $"<div class=\"nabu-callout\" data-callout=\"{c.Style}\"><p>{c.Words}</p></div>"))
            + "<p>Then close the window.</p>");

        // A reload brings the callouts back, and the picker shows the style of the line the cursor is on.
        await page.ReloadAsync();
        (await text.Locator(".nabu-callout").EvaluateAllAsync<string[]>("lines => lines.map(l => l.dataset.callout + ': ' + l.textContent)"))
            .Should().Equal(callouts.Select(c => $"{c.Style}: {c.Words}"));
        await Assertions.Expect(text.Locator(":scope > p")).ToHaveTextAsync(["Wait for the receipt to upload.", "Then close the window."]);
        await text.Locator(".nabu-callout[data-callout='warning']").ClickAsync();
        await Assertions.Expect(label).ToHaveAttributeAsync("aria-label", "Callout: Warning");

        // Readers: each callout a labelled note in the step's text, between its first and last paragraphs.
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}");
        var step = page.Locator("#step-2 .step-text");
        var notes = step.GetByRole(AriaRole.Note);
        await Assertions.Expect(notes).ToHaveCountAsync(4);
        for (var i = 0; i < callouts.Length; i++)
        {
            await Assertions.Expect(notes.Nth(i)).ToHaveClassAsync($"callout callout-{callouts[i].Style}");
            await Assertions.Expect(notes.Nth(i).Locator(".callout-label")).ToHaveTextAsync(callouts[i].Name);
            await Assertions.Expect(notes.Nth(i).Locator("p")).ToHaveTextAsync(callouts[i].Words);
        }

        await Assertions.Expect(step.Locator(":scope > p")).ToHaveTextAsync(["Wait for the receipt to upload.", "Then close the window."]);
        await Browser.CaptureAsync(page, "viewer-callouts-in-text");
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// EDT-09 to EDT-11: a text step is merged with the screenshot step after it (and the merge undone), a step is split
    /// at the cursor, a step without a screenshot gets one through the browser's screen sharing and loses it again, and
    /// steps of another guide are inserted from the dialog (and that undone too).
    /// </summary>
    [Fact]
    public async Task Steps_are_merged_split_given_a_new_screenshot_and_inserted_from_another_guide()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();

        // EDT-10: the browser's screen sharing, played by a canvas, so the test needs no screen and no prompt.
        await page.AddInitScriptAsync("""
            if (navigator.mediaDevices) {
              navigator.mediaDevices.getDisplayMedia = async () => {
                const canvas = Object.assign(document.createElement('canvas'), { width: 320, height: 200 });
                const ctx = canvas.getContext('2d');
                const paint = () => { ctx.fillStyle = '#4b0082'; ctx.fillRect(0, 0, 320, 200); };
                paint();
                setInterval(paint, 40);
                return canvas.captureStream(25);
              };
            }
            """);
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        var other = await SeedLongGuideAsync(server, TestAccount.Owner.Email, 3);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);

        async Task MenuAsync(Guid stepId, string item)
        {
            await Card(page, stepId).GetByRole(AriaRole.Button, new() { Name = "More actions" }).ClickAsync();
            await Card(page, stepId).GetByRole(AriaRole.Button, new() { Name = item }).ClickAsync();
        }

        // EDT-09: the text step takes the screenshot of the step after it, which is deleted.
        await MenuAsync(guide.Steps[1], "Merge with the next step");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(3);
        await Assertions.Expect(Card(page, guide.Steps[1]).Locator(".ql-editor p")).ToHaveTextAsync(["Wait for the receipt to upload.", "Click Submit"]);
        await Assertions.Expect(Card(page, guide.Steps[1]).Locator(".step-figure")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#undo")).ToHaveAttributeAsync("aria-label", "Undo: Merge steps 2 and 3");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // Undo brings the second step back and takes the screenshot off the first again.
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await Assertions.Expect(Card(page, guide.Steps[1]).Locator(".ql-editor p")).ToHaveTextAsync(["Wait for the receipt to upload."]);
        await Assertions.Expect(Card(page, guide.Steps[1]).Locator(".step-figure")).ToBeHiddenAsync();
        await Assertions.Expect(Card(page, guide.Steps[2]).Locator(".step-figure")).ToBeVisibleAsync();

        // EDT-09: split at the cursor; the screenshot stays with the first part.
        await Card(page, guide.Steps[0]).Locator(".ql-editor").ClickAsync();
        await page.Keyboard.PressAsync("End");
        for (var i = 0; i < "New expense".Length; i++)
        {
            await page.Keyboard.PressAsync("ArrowLeft");
        }

        await MenuAsync(guide.Steps[0], "Split at the cursor");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(5);
        var part = page.Locator(".step-card").Nth(1);
        await Assertions.Expect(part.Locator(".ql-editor")).ToHaveTextAsync("New expense");
        await Assertions.Expect(Card(page, guide.Steps[0]).Locator(".ql-editor")).ToHaveTextAsync("Click");
        await Assertions.Expect(Card(page, guide.Steps[0]).Locator(".step-figure")).ToBeVisibleAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // EDT-10: a step without a screenshot takes one through screen sharing; then it is removed again, after asking.
        var last = Card(page, guide.Steps[3]);
        await last.GetByRole(AriaRole.Button, new() { Name = "take a screenshot" }).ClickAsync();
        await Images.ExpectWidthAsync(last.Locator("img.step-original"), 320);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // EDT-09: steps 4 and 5 both have a screenshot now, so merging them asks which to keep. Keeping step 5's, step 5
        // stays with both texts and step 4 goes; Undo brings step 4 back with its own screenshot.
        await MenuAsync(guide.Steps[2], "Merge with the next step");
        var merge = page.GetByRole(AriaRole.Dialog, new() { Name = "Merge steps" });
        await Assertions.Expect(merge.GetByRole(AriaRole.Radio, new() { Name = "The screenshot of step 4" })).ToBeCheckedAsync();
        await merge.GetByRole(AriaRole.Radio, new() { Name = "The screenshot of step 5" }).CheckAsync();
        await merge.GetByRole(AriaRole.Button, new() { Name = "Merge", Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        await Assertions.Expect(Card(page, guide.Steps[2])).ToHaveCountAsync(0);
        await Assertions.Expect(last.Locator(".ql-editor p")).ToHaveTextAsync(["Click Submit", "Close the window."]);
        await Images.ExpectWidthAsync(last.Locator("img.step-original"), 320);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(5);
        await Images.ExpectWidthAsync(Card(page, guide.Steps[2]).Locator("img.step-original"), ImageWidth);
        await Assertions.Expect(last.Locator(".ql-editor p")).ToHaveTextAsync(["Close the window."]);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        // EDT-06 (ADR 0056, amended): removing a screenshot no longer asks first; Undo would bring it back.
        await MenuAsync(guide.Steps[3], "Remove screenshot");
        await Assertions.Expect(page.Locator("#undo")).ToHaveAttributeAsync("aria-label", "Undo: Remove the screenshot of step 5");
        await Assertions.Expect(last.Locator(".step-figure")).ToBeHiddenAsync();
        await Assertions.Expect(last.Locator(".step-dropzone")).ToBeVisibleAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // EDT-11: two of the three steps of another guide, inserted at the end; Undo takes them out again. The full-text
        // index takes a moment to include a guide made a moment ago: wait until a search finds it, as the dialog's does.
        var indexed = DateTime.UtcNow.AddSeconds(45);
        while (!await page.EvaluateAsync<bool>(
            "async ([q, id]) => (await window.nabu.api('GET', '/api/v1/guides?pageSize=20&q=' + encodeURIComponent(q))).items.some(g => g.id === id)",
            new object[] { "long process", other.ToString() }))
        {
            DateTime.UtcNow.Should().BeBefore(indexed, "the other guide should be found by its title");
            await Task.Delay(500, TestContext.Current.CancellationToken);
        }

        await page.GetByRole(AriaRole.Button, new() { Name = "Insert steps from another guide", Exact = true }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Insert steps from another guide" });
        await dialog.GetByLabel("Find a guide").FillAsync("long process");
        await dialog.Locator($"input[name='insert-guide'][value='{other}']").CheckAsync();
        await Assertions.Expect(dialog.Locator("#insert-steps-list input")).ToHaveCountAsync(3);
        await dialog.Locator("#insert-steps-list input").Nth(1).UncheckAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Insert 2 steps" }).ClickAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(7);
        await Assertions.Expect(page.Locator(".step-card").Nth(5).Locator(".ql-editor")).ToHaveTextAsync("Do part 1 of the process, then check the result");
        await Assertions.Expect(page.Locator(".step-card").Nth(6).Locator(".ql-editor")).ToHaveTextAsync("Do part 3 of the process, then check the result");
        await Images.ExpectWidthAsync(page.Locator(".step-card").Nth(6).Locator("img.step-original"), 1280);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // EDT-11 (ADR 0077): each copy says where it came from, with a link to that guide, which the person can read.
        var source = page.Locator(".step-card").Nth(5).Locator(".step-source");
        await Assertions.Expect(source).ToHaveTextAsync("Copied from A long process");
        await Assertions.Expect(source.GetByRole(AriaRole.Link, new() { Name = "A long process" })).ToHaveAttributeAsync("href", $"/guides/{other}");
        await Assertions.Expect(page.Locator(".step-card").Nth(0).Locator(".step-source")).ToBeHiddenAsync();
        await Browser.CaptureAsync(page, "editor-inserted-steps");
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(5);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // Saved: the split and the removal stay after a reload.
        await page.ReloadAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(5);
        await Assertions.Expect(page.Locator(".step-card").Nth(1).Locator(".ql-editor")).ToHaveTextAsync("New expense");
        await Assertions.Expect(Card(page, guide.Steps[3]).Locator(".step-figure")).ToBeHiddenAsync();
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// EDT-10 and EDT-06 (ADR 0056, amended): an image pasted on a step that has a screenshot replaces it, and Undo
    /// brings the old one back with its layers (Redo the pasted one), through a token the server made, never a file
    /// key; removing a screenshot and changing the status are undone too, the removal also from its toast. EDT-13: single
    /// keys act on the row that has the focus and never while typing, Ctrl+Shift+Enter publishes after asking, and the
    /// ? list shows the keys.
    /// </summary>
    [Fact]
    public async Task A_pasted_screenshot_replaces_the_step_s_undo_brings_it_back_and_keys_act_on_the_focused_row()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        var undo = page.Locator("#undo");
        var first = Card(page, guide.Steps[0]);
        await Images.ExpectWidthAsync(first.Locator("img.step-original"), ImageWidth);
        var original = await ImageKeyAsync(server, guide.Steps[0]);

        // EDT-10: an image pasted on the step's screenshot replaces it.
        await first.Locator(".step-frame").FocusAsync();
        await PasteImageAsync(first.Locator(".step-frame"), TestData.Screenshot(SKColors.Teal, 480, 300));
        await Images.ExpectWidthAsync(first.Locator("img.step-original"), 480);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Replace the screenshot of step 1");
        await Assertions.Expect(page.GetByText("The screenshot of step 1 was replaced.")).ToBeVisibleAsync();
        var pasted = await ImageKeyAsync(server, guide.Steps[0]);
        pasted.Should().NotBe(original);

        // Undo brings back the screenshot it had, with its highlight; Redo the pasted one; Undo again.
        await page.Locator("body").PressAsync("Control+z");
        await Images.ExpectWidthAsync(first.Locator("img.step-original"), ImageWidth);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await ImageKeyAsync(server, guide.Steps[0])).Should().Be(original);
        Rect((await GuideViewAsync(page, guide.Steps[0])).GetProperty("highlight")).Should().Be(Highlight);
        await page.Locator("body").PressAsync("Control+Shift+z");
        await Images.ExpectWidthAsync(first.Locator("img.step-original"), 480);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await ImageKeyAsync(server, guide.Steps[0])).Should().Be(pasted);
        await page.Locator("body").PressAsync("Control+z");
        await Images.ExpectWidthAsync(first.Locator("img.step-original"), ImageWidth);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // A removed screenshot comes back from the toast's Undo.
        var third = Card(page, guide.Steps[2]);
        await third.GetByRole(AriaRole.Button, new() { Name = "More actions" }).ClickAsync();
        await third.GetByRole(AriaRole.Button, new() { Name = "Remove screenshot" }).ClickAsync();
        await Assertions.Expect(third.Locator(".step-figure")).ToBeHiddenAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await page.Locator(".toast").Filter(new() { HasText = "The screenshot of step 3 was removed." }).GetByRole(AriaRole.Button, new() { Name = "Undo", Exact = true }).ClickAsync();
        await Images.ExpectWidthAsync(third.Locator("img.step-original"), ImageWidth);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await ImageKeyAsync(server, guide.Steps[2])).Should().NotBeNull();

        // EDT-13: N on a step's button adds a step below it and puts the focus in its text, where keys are typed.
        var second = Card(page, guide.Steps[1]);
        await second.GetByRole(AriaRole.Button, new() { Name = "Duplicate step" }).FocusAsync();
        await page.Keyboard.PressAsync("n");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(5);
        var added = page.Locator(".step-card").Nth(2);
        await Assertions.Expect(added.Locator(".ql-editor")).ToBeFocusedAsync();
        await page.Keyboard.TypeAsync("Check the receipt and the date");
        await Assertions.Expect(added.Locator(".ql-editor")).ToHaveTextAsync("Check the receipt and the date");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(5);

        // Tab leaves the text: D duplicates the row, Delete deletes it, and Undo brings it back.
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(added.GetByRole(AriaRole.Button, new() { Name = "Duplicate step" })).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("d");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(6);
        await Assertions.Expect(page.Locator(".step-card").Nth(3).Locator(".ql-editor")).ToHaveTextAsync("Check the receipt and the date");
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Duplicate step 3");
        await page.Keyboard.PressAsync("Delete");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(5);
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Delete step 3");
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(6);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // H adds a section heading below the focused row.
        await second.GetByRole(AriaRole.Button, new() { Name = "Delete step" }).FocusAsync();
        await page.Keyboard.PressAsync("h");
        await Assertions.Expect(page.Locator(".step-card").Nth(2)).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("section-card"));
        await Assertions.Expect(page.Locator(".step-card").Nth(2).Locator(".section-title")).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // LIB-10 and EDT-13: Ctrl+Shift+Enter publishes after asking; Undo puts the status back.
        await second.GetByRole(AriaRole.Button, new() { Name = "Delete step" }).FocusAsync();
        await page.Keyboard.PressAsync("Control+Shift+Enter");
        await page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "Confirm" }).ClickAsync();
        await Assertions.Expect(page.Locator("#guide-status")).ToHaveValueAsync("Published");
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Change the status to Published");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await GuideStatusAsync(server, guide.Id)).Should().Be(GuideStatus.Published);
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(page.Locator("#guide-status")).ToHaveValueAsync("Draft");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await GuideStatusAsync(server, guide.Id)).Should().Be(GuideStatus.Draft);

        // The ? list names the keys.
        await page.Locator("body").PressAsync("?");
        var shortcuts = page.GetByRole(AriaRole.Dialog, new() { Name = "Keyboard shortcuts" });
        await Assertions.Expect(shortcuts.GetByRole(AriaRole.Row, new() { Name = "Add a step below (at the end when no row has the focus) N" })).ToBeVisibleAsync();
        await Assertions.Expect(shortcuts.GetByRole(AriaRole.Row, new() { Name = "Merge the step with the next step M" })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#shortcuts-dialog")).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(shortcuts).ToBeHiddenAsync();
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// GEN-05 (ADR 0033, amended): a step generated in a workspace with auto zoom off keeps the crop around what was
    /// clicked as a suggestion. One button applies it, then shows the whole screenshot again; Z does the same on the
    /// focused row, and Undo takes either back. A step without a suggestion has no such button.
    /// </summary>
    [Fact]
    public async Task A_suggested_crop_is_applied_and_taken_off_with_one_button_or_Z_and_undone()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        var suggested = new StepView { Highlight = Highlight }.WithSuggestedCrop(ImageWidth, ImageHeight);
        suggested.SuggestedCrop.Should().NotBeNull();
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NabuDbContext>();
            var row = await db.Steps.SingleAsync(s => s.Id == guide.Steps[0], TestContext.Current.CancellationToken);
            row.ViewJson = suggested.Normalize(ImageWidth, ImageHeight).ToJson();
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        var undo = page.Locator("#undo");
        var first = Card(page, guide.Steps[0]);
        var frame = first.Locator(".step-frame");
        var zoomIn = first.GetByRole(AriaRole.Button, new() { Name = "Zoom in as suggested" });
        await Assertions.Expect(zoomIn).ToBeVisibleAsync();
        await Assertions.Expect(zoomIn).ToHaveAttributeAsync("aria-keyshortcuts", "Z");
        await Assertions.Expect(Card(page, guide.Steps[2]).Locator(".step-suggested-crop")).ToBeHiddenAsync();
        await Assertions.Expect(frame).ToHaveAttributeAsync("data-layers", new System.Text.RegularExpressions.Regex("\"crop\":false"));

        // The button applies the suggestion as the crop, and then offers the whole screenshot.
        await zoomIn.ClickAsync();
        var whole = first.GetByRole(AriaRole.Button, new() { Name = "Show the whole screenshot" });
        await Assertions.Expect(whole).ToBeFocusedAsync();
        await Assertions.Expect(frame).ToHaveAttributeAsync("data-layers", new System.Text.RegularExpressions.Regex("\"crop\":true"));
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Zoom in on step 1");
        var view = await GuideViewAsync(page, guide.Steps[0]);
        Rect(view.GetProperty("crop")).Should().Be(suggested.SuggestedCrop);
        Rect(view.GetProperty("suggestedCrop")).Should().Be(suggested.SuggestedCrop);

        // Z on the focused row takes the crop off; Undo puts it back, and Undo again takes it off.
        await page.Keyboard.PressAsync("z");
        await Assertions.Expect(zoomIn).ToBeVisibleAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Show the whole screenshot of step 1");
        (await GuideViewAsync(page, guide.Steps[0])).GetProperty("crop").ValueKind.Should().Be(JsonValueKind.Null);
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(whole).ToBeVisibleAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        Rect((await GuideViewAsync(page, guide.Steps[0])).GetProperty("crop")).Should().Be(suggested.SuggestedCrop);
        await page.Locator("body").PressAsync("Control+z");
        await Assertions.Expect(zoomIn).ToBeVisibleAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        var after = await GuideViewAsync(page, guide.Steps[0]);
        after.GetProperty("crop").ValueKind.Should().Be(JsonValueKind.Null);
        Rect(after.GetProperty("suggestedCrop")).Should().Be(suggested.SuggestedCrop, "the suggestion stays to be applied again");

        // Typing z in the step's text types it.
        await first.Locator(".ql-editor").ClickAsync();
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.TypeAsync(" z");
        await Assertions.Expect(first.Locator(".ql-editor")).ToHaveTextAsync("Click New expense z");
        await Assertions.Expect(zoomIn).ToBeVisibleAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// EDT-13 (ADR 0056): the keys of the shortcuts list for the row that has the focus, each doing what its menu item
    /// does: M merges the step with the next, S splits it where the cursor was in its text (also after typing there),
    /// Alt+↓ moves it down, Backspace deletes it, C adds a callout below, I inserts steps of another guide below, E opens
    /// the image editor, R asks for a file, Ctrl+V pastes a screenshot, T takes one with screen sharing and X asks the
    /// browser extension for one, which, when the extension is not there, says how to get it. A reload shows it all saved.
    /// </summary>
    [Fact]
    public async Task EDT13_each_key_of_the_shortcuts_list_acts_on_the_focused_row()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();

        // EDT-10: the browser's screen sharing, played by a canvas that counts the requests, so no screen or prompt is needed.
        await page.AddInitScriptAsync("""
            window.screenShares = 0;
            if (navigator.mediaDevices) {
              navigator.mediaDevices.getDisplayMedia = async () => {
                window.screenShares++;
                const canvas = Object.assign(document.createElement('canvas'), { width: 320, height: 200 });
                const ctx = canvas.getContext('2d');
                const paint = () => { ctx.fillStyle = '#4b0082'; ctx.fillRect(0, 0, 320, 200); };
                paint();
                setInterval(paint, 40);
                return canvas.captureStream(25);
              };
            }
            """);
        // R: the file chooser the browser would show, caught from the start (catching it from the key press races it).
        var chosen = new TaskCompletionSource<IFileChooser>();
        page.FileChooser += (_, chooser) => chosen.TrySetResult(chooser);
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        await _browser.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"], new() { Origin = server.BaseUrl });
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        var other = await SeedLongGuideAsync(server, TestAccount.Owner.Email, 3);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        var undo = page.Locator("#undo");
        var cards = page.Locator(".step-card");
        var first = Card(page, guide.Steps[0]);
        var second = Card(page, guide.Steps[1]);
        ILocator Button(ILocator row) => row.GetByRole(AriaRole.Button, new() { Name = "Duplicate step" });

        // M: the text step takes the screenshot and the text of the step after it.
        await Button(second).FocusAsync();
        await page.Keyboard.PressAsync("m");
        await Assertions.Expect(cards).ToHaveCountAsync(3);
        await Assertions.Expect(second.Locator(".ql-editor p")).ToHaveTextAsync(["Wait for the receipt to upload.", "Click Submit"]);
        await Assertions.Expect(second.Locator(".step-figure")).ToBeVisibleAsync();
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Merge steps 2 and 3");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // S: the cursor placed before "New expense", then words typed there; the split is where the cursor is now.
        await first.Locator(".ql-editor").ClickAsync();
        await page.Keyboard.PressAsync("End");
        for (var i = 0; i < "New expense".Length; i++)
        {
            await page.Keyboard.PressAsync("ArrowLeft");
        }

        await page.Keyboard.TypeAsync("the ");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(Button(first)).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("s");
        await Assertions.Expect(cards).ToHaveCountAsync(4);
        var part = cards.Nth(1);
        await Assertions.Expect(part.Locator(".ql-editor")).ToHaveTextAsync("New expense");
        await Assertions.Expect(first.Locator(".ql-editor")).ToHaveTextAsync("Click the");
        await Assertions.Expect(part.Locator(".ql-editor")).ToBeFocusedAsync();
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Split step 1");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        var partId = Guid.Parse((await part.GetAttributeAsync("data-step-id"))!);

        // Alt+↓ moves the step below the next one, with the focus; Backspace then deletes it.
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(Button(part)).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Alt+ArrowDown");
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], guide.Steps[1], partId, guide.Steps[3]);
        await Assertions.Expect(Button(Card(page, partId))).ToBeFocusedAsync();
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Move step 2");
        await page.Keyboard.PressAsync("Backspace");
        await Assertions.Expect(cards).ToHaveCountAsync(3);
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Delete step 3");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // C: a callout below the focused row, its text ready for typing.
        await Button(first).FocusAsync();
        await page.Keyboard.PressAsync("c");
        await Assertions.Expect(cards).ToHaveCountAsync(4);
        await Assertions.Expect(cards.Nth(1)).ToHaveClassAsync(new System.Text.RegularExpressions.Regex("callout-card"));
        await Assertions.Expect(cards.Nth(1).Locator(".ql-editor")).ToBeFocusedAsync();
        await page.Keyboard.TypeAsync("Keep the receipt.");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Edit callout");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        var calloutId = Guid.Parse((await cards.Nth(1).GetAttributeAsync("data-step-id"))!);

        // I: the dialog inserts below the focused row. The guides are listed before anything is searched for, so the
        // full-text index plays no part.
        await Button(second).FocusAsync();
        await page.Keyboard.PressAsync("i");
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Insert steps from another guide" });
        await Assertions.Expect(dialog).ToBeVisibleAsync();
        await dialog.Locator($"input[name='insert-guide'][value='{other}']").CheckAsync();
        await Assertions.Expect(dialog.Locator("#insert-steps-list input")).ToHaveCountAsync(3);
        await dialog.Locator("#insert-steps-list input").Nth(1).UncheckAsync();
        await dialog.Locator("#insert-steps-list input").Nth(2).UncheckAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Insert 1 step" }).ClickAsync();
        await Assertions.Expect(cards).ToHaveCountAsync(5);
        await Assertions.Expect(cards.Nth(3).Locator(".ql-editor")).ToHaveTextAsync("Do part 1 of the process, then check the result");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        var insertedId = Guid.Parse((await cards.Nth(3).GetAttributeAsync("data-step-id"))!);

        // E: the image editor, for this step's screenshot; Esc closes it unchanged.
        await Button(first).FocusAsync();
        await page.Keyboard.PressAsync("e");
        var modal = page.Locator("#image-editor");
        await Assertions.Expect(modal).ToHaveAttributeAsync("data-ready", "true");
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(modal).ToBeHiddenAsync();
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Insert steps from “A long process”");

        // R: the browser asks for a file, which replaces the screenshot.
        await Button(first).FocusAsync();
        await page.Keyboard.PressAsync("r");
        var chooser = await chosen.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await chooser.SetFilesAsync(new FilePayload { Name = "new.png", MimeType = "image/png", Buffer = TestData.Screenshot(SKColors.Coral, 400, 250) });
        await Images.ExpectWidthAsync(first.Locator("img.step-original"), 400);
        await Assertions.Expect(undo).ToHaveAttributeAsync("aria-label", "Undo: Replace the screenshot of step 1");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // Ctrl+V with an image copied: it replaces the screenshot of the step that has the focus.
        await page.EvaluateAsync(
            """
            async base64 => {
              const bytes = Uint8Array.from(atob(base64), c => c.charCodeAt(0));
              await navigator.clipboard.write([new ClipboardItem({ 'image/png': new Blob([bytes], { type: 'image/png' }) })]);
            }
            """,
            Convert.ToBase64String(TestData.Screenshot(SKColors.Teal, 480, 300)));
        await first.Locator(".step-frame").FocusAsync();
        await page.Keyboard.PressAsync("Control+v");
        await Images.ExpectWidthAsync(first.Locator("img.step-original"), 480);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // T: one request to share the screen, and its picture becomes the screenshot.
        await Button(first).FocusAsync();
        await page.Keyboard.PressAsync("t");
        await Images.ExpectWidthAsync(first.Locator("img.step-original"), 320);
        (await page.EvaluateAsync<int>("() => window.screenShares")).Should().Be(1);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // X: without the browser extension, a dialog says how to get it.
        await Button(first).FocusAsync();
        await page.Keyboard.PressAsync("x");
        var extension = page.GetByRole(AriaRole.Dialog, new() { Name = "Capture a tab with the browser extension" });
        await Assertions.Expect(extension).ToBeVisibleAsync();
        await Assertions.Expect(extension.Locator("#extension-missing")).ToContainTextAsync("It is not installed in this browser");
        await Assertions.Expect(extension.Locator("#extension-signed-out")).ToBeHiddenAsync();
        await Assertions.Expect(page.Locator("#extension-capture-dialog")).ToBeFocusedAsync();
        await Browser.CaptureAsync(page, "editor-extension-missing");
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(extension).ToBeHiddenAsync();

        // Saved: a reload has every row as the keys left them.
        await page.ReloadAsync();
        await Assertions.Expect(cards).ToHaveCountAsync(5);
        (await StepIdsAsync(page)).Should().Equal(guide.Steps[0], calloutId, guide.Steps[1], insertedId, guide.Steps[3]);
        await Assertions.Expect(first.Locator(".ql-editor")).ToHaveTextAsync("Click the");
        await Assertions.Expect(Card(page, calloutId).Locator(".ql-editor")).ToHaveTextAsync("Keep the receipt.");
        await Assertions.Expect(second.Locator(".ql-editor p")).ToHaveTextAsync(["Wait for the receipt to upload.", "Click Submit"]);
        await Images.ExpectWidthAsync(first.Locator("img.step-original"), 320);
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// EDT-13: the keys that work anywhere in the editor, text boxes included. Ctrl+S saves at once: the page's clock is
    /// stopped, so the autosave, which waits for typing to pause, cannot be what saved. Ctrl+B, Ctrl+I and Ctrl+U format
    /// the words typed next, and Ctrl+Z in a text box undoes the typing there, not the editor's last change.
    /// </summary>
    [Fact]
    public async Task EDT13_ctrl_S_saves_at_once_and_the_text_keys_format_and_undo_typing()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.Clock.InstallAsync();
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        var text = Card(page, guide.Steps[1]).Locator(".ql-editor");

        // Ctrl+Z in a text box nothing was typed in leaves its text alone: the text it opened with is not an edit.
        var last = Card(page, guide.Steps[3]).Locator(".ql-editor");
        await last.ClickAsync();
        await page.Keyboard.PressAsync("Control+z");
        await Assertions.Expect(last).ToHaveTextAsync("Close the window.");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        await Assertions.Expect(page.Locator("#undo")).ToBeDisabledAsync();
        (await StepHtmlAsync(page, guide.Steps[3])).Should().Be("<p>Close the window.</p>");

        // From here the page's clock stands still, so nothing is saved unless a key saves it.
        await page.Clock.PauseAtAsync(DateTime.UtcNow.AddSeconds(2));

        // Ctrl+B, Ctrl+I and Ctrl+U, each on and off again.
        await text.ClickAsync();
        await page.Keyboard.PressAsync("End");
        await page.Keyboard.TypeAsync(" Then ");
        await page.Keyboard.PressAsync("Control+b");
        await page.Keyboard.TypeAsync("check");
        await page.Keyboard.PressAsync("Control+b");
        await page.Keyboard.TypeAsync(" the ");
        await page.Keyboard.PressAsync("Control+i");
        await page.Keyboard.TypeAsync("date");
        await page.Keyboard.PressAsync("Control+i");
        await page.Keyboard.TypeAsync(" and ");
        await page.Keyboard.PressAsync("Control+u");
        await page.Keyboard.TypeAsync("time");
        await page.Keyboard.PressAsync("Control+u");
        await page.Keyboard.TypeAsync(".");
        const string Formatted = "<p>Wait for the receipt to upload. Then <strong>check</strong> the <em>date</em> and <u>time</u>.</p>";
        (await text.InnerHTMLAsync()).Should().Be(Formatted);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "dirty");

        // Ctrl+S, in the text box: the change goes to the server now. (jQuery hands on the answer with a timer, so the
        // editor sees it once the clock runs again; the server has the change.)
        var save = await page.RunAndWaitForRequestAsync(
            () => page.Keyboard.PressAsync("Control+s"),
            r => r.Method == "PATCH" && r.Url.EndsWith($"/steps/{guide.Steps[1]}", StringComparison.Ordinal));
        JsonDocument.Parse(save.PostData!).RootElement.GetProperty("instructionHtml").GetString().Should().Be(Formatted);
        await Assertions.Expect(text).ToBeFocusedAsync();
        await page.Clock.ResumeAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await StepHtmlAsync(page, guide.Steps[1])).Should().Be(Formatted);

        // Ctrl+Z in the text box: Quill's own undo takes back what was typed last; the editor's history is not used.
        // Typing that pauses for more than a second starts a new step of Quill's history.
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        await page.Keyboard.TypeAsync(" Keep it.");
        await Assertions.Expect(text).ToHaveTextAsync("Wait for the receipt to upload. Then check the date and time. Keep it.");
        await page.Keyboard.PressAsync("Control+z");
        await Assertions.Expect(text).ToHaveTextAsync("Wait for the receipt to upload. Then check the date and time.");
        await Assertions.Expect(text).ToBeFocusedAsync();
        await Assertions.Expect(page.Locator("#history-announcer")).ToBeEmptyAsync();
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        await page.ReloadAsync();
        (await Card(page, guide.Steps[1]).Locator(".ql-editor").InnerHTMLAsync()).Should().Be(Formatted);
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// EDT-13 and A11Y-02 (ADR 0056): every key the shortcuts list gives for the image editor. A, R, O, L, T, N and S add
    /// an arrow, a rectangle, an ellipse, a line, a text label, a numbered badge and a spotlight, each selected so the
    /// arrow keys place it and Alt with the arrows resizes it; P starts and stops drawing, and Esc stops it without
    /// closing the editor; B adds a blur and Delete removes it; H hides and shows the highlight and C turns cropping on;
    /// ← and → choose a colour; Shift+Tab selects backwards. Applied, each of them is saved.
    /// </summary>
    [Fact]
    public async Task EDT13_each_key_of_the_image_editor_adds_or_switches_its_tool()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        var first = Card(page, guide.Steps[0]);

        // E opens the image editor of the focused step, with the focus on the dialog.
        await first.GetByRole(AriaRole.Button, new() { Name = "Duplicate step" }).FocusAsync();
        await page.Keyboard.PressAsync("e");
        var modal = page.Locator("#image-editor");
        await Assertions.Expect(modal).ToHaveAttributeAsync("data-ready", "true");
        var tools = modal.GetByRole(AriaRole.Toolbar, new() { Name = "Annotate" });
        var freehand = tools.GetByRole(AriaRole.Button, new() { Name = "Draw freehand" });
        var remove = modal.GetByRole(AriaRole.Button, new() { Name = "Remove annotation" });
        var removeBlur = modal.GetByRole(AriaRole.Button, new() { Name = "Remove blur" });
        var canvas = modal.Locator(".upper-canvas");
        ILocator Colour(string name) => modal.GetByRole(AriaRole.Radio, new() { Name = name, Exact = true });

        // P starts drawing and Esc stops it; the editor stays open with what it has.
        await page.Keyboard.PressAsync("p");
        await Assertions.Expect(freehand).ToHaveAttributeAsync("aria-pressed", "true");
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(freehand).ToHaveAttributeAsync("aria-pressed", "false");
        await Assertions.Expect(modal).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bshow\b"));
        await Assertions.Expect(modal).ToHaveAttributeAsync("data-ready", "true");

        // ← and → in the colours: red, for what is added next.
        await Colour("Orange").FocusAsync();
        await page.Keyboard.PressAsync("ArrowRight");
        await page.Keyboard.PressAsync("ArrowRight");
        await Assertions.Expect(Colour("Blue")).ToHaveAttributeAsync("aria-checked", "true");
        await page.Keyboard.PressAsync("ArrowLeft");
        await Assertions.Expect(Colour("Red")).ToHaveAttributeAsync("aria-checked", "true");
        await Assertions.Expect(Colour("Red")).ToBeFocusedAsync();

        // A, then R: each adds its annotation, selected.
        await Assertions.Expect(remove).ToBeDisabledAsync();
        await page.Keyboard.PressAsync("a");
        await Assertions.Expect(remove).ToBeEnabledAsync();
        await page.Keyboard.PressAsync("r");

        // On the screenshot, the arrow keys move the rectangle (Shift: ten pixels) and Alt with them resizes it.
        await canvas.FocusAsync();
        await page.Keyboard.PressAsync("ArrowLeft");
        await page.Keyboard.PressAsync("ArrowLeft");
        await page.Keyboard.PressAsync("Shift+ArrowUp");
        await page.Keyboard.PressAsync("Alt+ArrowLeft");
        await page.Keyboard.PressAsync("Alt+ArrowUp");
        await page.Keyboard.PressAsync("Alt+ArrowDown");
        await page.Keyboard.PressAsync("Alt+ArrowDown");
        await page.Keyboard.PressAsync("Alt+ArrowDown");

        // O and L; T adds a label and puts the focus in its text; Tab leaves the text.
        await page.Keyboard.PressAsync("o");
        await page.Keyboard.PressAsync("l");
        var label = modal.GetByLabel("Label text", new() { Exact = true });
        await Assertions.Expect(label).ToBeHiddenAsync();
        await page.Keyboard.PressAsync("t");
        await Assertions.Expect(label).ToBeFocusedAsync();
        await page.Keyboard.TypeAsync("Total");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(label).Not.ToBeFocusedAsync();

        // N adds badge 1, S a spotlight.
        var number = modal.GetByLabel("Badge number", new() { Exact = true });
        await page.Keyboard.PressAsync("n");
        await Assertions.Expect(number).ToHaveValueAsync("1");
        await Assertions.Expect(label).ToBeHiddenAsync();
        await page.Keyboard.PressAsync("s");
        await Assertions.Expect(number).ToBeHiddenAsync();

        // P on and off again; then on, for a stroke, which turns it off.
        await page.Keyboard.PressAsync("p");
        await Assertions.Expect(freehand).ToHaveAttributeAsync("aria-pressed", "true");
        await page.Keyboard.PressAsync("p");
        await Assertions.Expect(freehand).ToHaveAttributeAsync("aria-pressed", "false");
        await page.Keyboard.PressAsync("p");
        await Assertions.Expect(freehand).ToHaveAttributeAsync("aria-pressed", "true");
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(freehand).ToHaveAttributeAsync("aria-pressed", "false");
        await Assertions.Expect(modal).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bshow\b"));
        await page.Keyboard.PressAsync("p");
        var at = await CanvasPointsAsync(modal);
        var start = at(100, 460);
        await page.Mouse.MoveAsync(start.X, start.Y);
        await page.Mouse.DownAsync();
        foreach (var (x, y) in new[] { at(160, 520), at(240, 470) })
        {
            await page.Mouse.MoveAsync(x, y, new() { Steps = 8 });
        }

        await page.Mouse.UpAsync();
        await Assertions.Expect(freehand).ToHaveAttributeAsync("aria-pressed", "false");

        // B adds a blur, Delete removes it, B again.
        await Assertions.Expect(canvas).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("b");
        await Assertions.Expect(removeBlur).ToBeEnabledAsync();
        await page.Keyboard.PressAsync("Delete");
        await Assertions.Expect(removeBlur).ToBeDisabledAsync();
        await page.Keyboard.PressAsync("b");
        await Assertions.Expect(removeBlur).ToBeEnabledAsync();

        // H hides the highlight and shows it again; C turns cropping on.
        var highlight = modal.Locator("#ie-highlight");
        await Assertions.Expect(highlight).ToBeCheckedAsync();
        await page.Keyboard.PressAsync("h");
        await Assertions.Expect(highlight).Not.ToBeCheckedAsync();
        await page.Keyboard.PressAsync("h");
        await Assertions.Expect(highlight).ToBeCheckedAsync();
        await Assertions.Expect(modal.Locator("#ie-crop")).Not.ToBeCheckedAsync();
        await page.Keyboard.PressAsync("c");
        await Assertions.Expect(modal.Locator("#ie-crop")).ToBeCheckedAsync();

        // Shift+Tab on the screenshot selects backwards from the blur: the stroke, then the badge.
        await canvas.FocusAsync();
        await page.Keyboard.PressAsync("Shift+Tab");
        await Assertions.Expect(modal.Locator("#ie-announcer")).ToContainTextAsync("Selected: Freehand drawing");
        await page.Keyboard.PressAsync("Shift+Tab");
        await Assertions.Expect(modal.Locator("#ie-announcer")).ToContainTextAsync("Selected: Numbered badge 1");
        await Assertions.Expect(canvas).ToBeFocusedAsync();
        await Browser.CaptureAsync(page, "editor-image-keys");
        await modal.GetByRole(AriaRole.Button, new() { Name = "Apply" }).ClickAsync();
        await Assertions.Expect(modal).ToBeHiddenAsync();
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // Saved: one annotation of each kind (spotlights first), the rectangle where the keys put it, a blur, the crop
        // and the highlight.
        var view = await GuideViewAsync(page, guide.Steps[0]);
        var annotations = view.GetProperty("annotations").EnumerateArray().ToList();
        annotations.Select(a => a.GetProperty("kind").GetString()).Should().Equal("Spotlight", "Arrow", "Rectangle", "Ellipse", "Line", "Text", "Badge", "Freehand");
        annotations.Select(a => a.GetProperty("color").GetString()).Should().AllBe("#DC2626");
        Rect(annotations[2].GetProperty("box")).Should().Be(new ImageRect(418, 265, 199, 92), "the arrow keys moved it 2 left and 10 up; Alt made it 1 narrower and 2 taller");
        annotations[5].GetProperty("text").GetString().Should().Be("Total");
        annotations[6].GetProperty("number").GetInt32().Should().Be(1);
        view.GetProperty("blurs").GetArrayLength().Should().Be(1);
        view.GetProperty("crop").ValueKind.Should().Be(JsonValueKind.Object);
        Rect(view.GetProperty("highlight")).Should().Be(Highlight);
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>A step's stored text, from the API.</summary>
    private static async Task<string?> StepHtmlAsync(IPage page, Guid stepId)
    {
        var guideId = await page.EvaluateAsync<string>("() => JSON.parse(document.getElementById('editor-data').textContent).id");
        var json = await page.EvaluateAsync<string>("async url => await (await fetch(url)).text()", $"/api/v1/guides/{guideId}");
        return JsonDocument.Parse(json).RootElement.GetProperty("steps").EnumerateArray()
            .Single(s => s.GetProperty("id").GetGuid() == stepId).GetProperty("instructionHtml").GetString();
    }

    /// <summary>Pastes an image on an element, as the browser does when a person presses Ctrl+V with one copied.</summary>
    private static Task<JsonElement?> PasteImageAsync(ILocator target, byte[] png) =>
        target.EvaluateAsync(
            """
            (el, base64) => {
              const bytes = Uint8Array.from(atob(base64), c => c.charCodeAt(0));
              const data = new DataTransfer();
              data.items.add(new File([bytes], 'pasted.png', { type: 'image/png' }));
              el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
            }
            """,
            Convert.ToBase64String(png));

    private static async Task<GuideStatus> GuideStatusAsync(NabuServer server, Guid guideId)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Guides
            .Where(g => g.Id == guideId).Select(g => g.Status).SingleAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A step's view as the editor page has it now (from the API, so it is what was saved).</summary>
    /// <summary>
    /// EDT-12 (ADR 0057), acceptance criterion 4 in the browser: from the History panel a person saves the guide as a
    /// named version, changes it, compares the version with the guide now (each text side by side: words struck through
    /// as it was, words added as it is; the row that went), and restores the version; the editor reloads with the guide as
    /// it was, and the history shows the version kept before the restore and the restore's own. A version can be saved
    /// without a name.
    /// </summary>
    [Fact]
    public async Task Versions_are_saved_compared_word_by_word_and_restored_from_the_history_panel()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);

        // The guide as it is, saved under a name.
        await page.GetByRole(AriaRole.Button, new() { Name = "History" }).ClickAsync();
        var panel = page.Locator("#history-panel");
        await Assertions.Expect(panel.GetByRole(AriaRole.Heading, new() { Name = "Version history" })).ToBeVisibleAsync();
        await Assertions.Expect(panel.Locator("#versions-empty")).ToBeVisibleAsync();
        await panel.GetByLabel("Save this version").FillAsync("As recorded");
        await panel.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
        await Assertions.Expect(panel.Locator(".version-label")).ToHaveTextAsync(["Version 1 · As recorded"]);
        await Assertions.Expect(panel.Locator("#versions-announcer")).ToHaveTextAsync("Version 1 saved as “As recorded”.");
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(panel).Not.ToBeVisibleAsync();

        // Then step 1 says something else and step 2 goes.
        await Card(page, guide.Steps[0]).Locator(".ql-editor").ClickAsync();
        await page.Keyboard.PressAsync("ControlOrMeta+A");
        await page.Keyboard.TypeAsync("Click New report");
        await Card(page, guide.Steps[1]).GetByRole(AriaRole.Button, new() { Name = "Delete step" }).ClickAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(3);

        // Version 1 compared with the guide now: the words that changed, and the step that went.
        await page.GetByRole(AriaRole.Button, new() { Name = "History" }).ClickAsync();
        await panel.GetByRole(AriaRole.Button, new() { Name = "Actions for version 1" }).ClickAsync();
        await panel.GetByRole(AriaRole.Button, new() { Name = "Compare with now" }).ClickAsync();
        var compare = page.GetByRole(AriaRole.Dialog, new() { Name = "Version 1 compared with the guide now" });
        await Assertions.Expect(compare).ToBeVisibleAsync();
        await Assertions.Expect(compare.Locator("#version-compare-summary")).ToHaveTextAsync("2 rows changed.");
        var changed = compare.Locator(".version-diff-row[data-change='Changed']");
        await Assertions.Expect(changed.Locator("del")).ToHaveTextAsync("removed: expense");
        await Assertions.Expect(changed.Locator("ins")).ToHaveTextAsync("added: report");
        await Assertions.Expect(changed.Locator(".version-diff-side-label")).ToHaveTextAsync(["Version 1", "Now"]);
        await Assertions.Expect(changed.Locator("[data-side='before']")).ToHaveTextAsync("Version 1Click New removed: expense");
        await Assertions.Expect(changed.Locator("[data-side='after']")).ToHaveTextAsync("NowClick New added: report");
        var removed = compare.Locator(".version-diff-row[data-change='Removed']");
        await Assertions.Expect(removed.GetByRole(AriaRole.Heading)).ToHaveTextAsync("Step 2");
        await Assertions.Expect(removed.Locator("del")).ToHaveTextAsync("removed: Wait for the receipt to upload.");
        await Assertions.Expect(removed.Locator("[data-side='after']")).ToHaveTextAsync("NowNot there.");
        await Assertions.Expect(compare.Locator(".version-diff-row[data-change='Same']")).ToHaveCountAsync(2);
        await Assertions.Expect(compare.Locator(".version-diff-row[data-change='Same']").First).ToBeHiddenAsync();
        await compare.GetByLabel("Show unchanged rows").CheckAsync();
        await Assertions.Expect(compare.Locator(".version-diff-row[data-change='Same']").First).ToBeVisibleAsync();
        await Browser.CaptureAsync(page, "editor-version-compare");

        // Restored from the comparison, after a confirmation.
        await compare.GetByRole(AriaRole.Button, new() { Name = "Restore version 1" }).ClickAsync();
        var confirm = page.GetByRole(AriaRole.Dialog, new() { Name = "Restore version 1?" });
        await Assertions.Expect(confirm).ToBeVisibleAsync();
        await confirm.GetByRole(AriaRole.Button, new() { Name = "Restore", Exact = true }).ClickAsync();

        // The editor reloads with the guide as version 1 was, and says so.
        await Assertions.Expect(page.Locator("#version-restored")).ToContainTextAsync("Version 1 restored.");
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(4);
        (await StepIdsAsync(page)).Should().Equal(guide.Steps);
        await Assertions.Expect(Card(page, guide.Steps[0]).Locator(".ql-editor")).ToHaveTextAsync("Click New expense");
        await page.GetByRole(AriaRole.Button, new() { Name = "History" }).ClickAsync();
        await Assertions.Expect(panel.Locator(".version-label")).ToHaveTextAsync(["Version 3 · Restored version 1", "Version 2 · Before restoring version 1", "Version 1 · As recorded"]);
        await Browser.CaptureAsync(page, "editor-version-history");

        // A version is named from its menu.
        await panel.GetByRole(AriaRole.Button, new() { Name = "Actions for version 2" }).ClickAsync();
        await panel.GetByRole(AriaRole.Button, new() { Name = "Name this version" }).ClickAsync();
        var naming = page.GetByRole(AriaRole.Dialog, new() { Name = "Name version 2" });
        await Assertions.Expect(naming.GetByLabel("Name")).ToBeFocusedAsync();
        await naming.GetByLabel("Name").FillAsync("Report draft");
        await naming.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Assertions.Expect(panel.Locator(".version-label").Nth(1)).ToHaveTextAsync("Version 2 · Report draft");
        await Assertions.Expect(naming).ToBeHiddenAsync();

        // A version saved without a name is kept for good all the same.
        await panel.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
        await Assertions.Expect(panel.Locator(".version-label").First).ToHaveTextAsync("Version 4 · Saved without a name");
        await Assertions.Expect(panel.Locator("#versions-announcer")).ToHaveTextAsync("Version 4 saved.");
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    private static async Task<JsonElement> GuideViewAsync(IPage page, Guid stepId)
    {
        var guideId = await page.EvaluateAsync<string>("() => JSON.parse(document.getElementById('editor-data').textContent).id");
        var json = await page.EvaluateAsync<string>("async url => await (await fetch(url)).text()", $"/api/v1/guides/{guideId}");
        return JsonDocument.Parse(json).RootElement.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == stepId).GetProperty("view");
    }

    /// <summary>
    /// Draws the step's saved annotations with the editor's painter over the editor's image, and compares the result
    /// with the image readers get. <c>far</c> is the share of pixels that differ by more than 32 in a channel.
    /// <c>kinds</c> compares each annotation on its own, around it (a spotlight's dimming covers the whole image): the
    /// pixels it changes are those that differ, by more than 32, from the editor's drawing without it; <c>own</c> counts
    /// those of the editor's drawing, and <c>mismatch</c> is the share of the pixels either drawing changes where the
    /// two drawings differ. A kind the server leaves out, draws elsewhere, thicker or in another colour mismatches.
    /// </summary>
    private const string CompareScript = """
        async ({ guideId, stepId }) => {
          const data = JSON.parse(document.getElementById('editor-data').textContent);
          const view = data.steps.find(s => s.id === stepId).view;
          const load = async url => createImageBitmap(await (await fetch(url)).blob());
          const [reader, base] = await Promise.all([load(`/guides/${guideId}/steps/${stepId}/image`), load(`/guides/${guideId}/steps/${stepId}/editable`)]);
          const pixels = draw => {
            const canvas = document.createElement('canvas');
            canvas.width = base.width;
            canvas.height = base.height;
            const ctx = canvas.getContext('2d');
            draw(ctx);
            return ctx.getImageData(0, 0, canvas.width, canvas.height).data;
          };
          const painter = window.nabu.annotations.create(data.annotationStyle);
          await painter.ready();
          const draw = annotations => pixels(ctx => {
            ctx.drawImage(base, 0, 0);
            painter.drawAll(ctx, annotations, base.width, base.height);
          });
          const drawn = draw(view.annotations);
          const plain = pixels(ctx => ctx.drawImage(base, 0, 0));
          const served = pixels(ctx => ctx.drawImage(reader, 0, 0));
          const distance = (a, b, i) => Math.max(Math.abs(a[i] - b[i]), Math.abs(a[i + 1] - b[i + 1]), Math.abs(a[i + 2] - b[i + 2]));
          const compare = (a, b) => {
            let total = 0;
            let far = 0;
            for (let i = 0; i < a.length; i += 4) {
              const d = distance(a, b, i);
              total += d;
              if (d > 32) {
                far++;
              }
            }

            return { mean: total / (a.length / 4), far: far / (a.length / 4) };
          };
          const measure = document.createElement('canvas').getContext('2d');
          const margin = painter.unit(base.width, base.height) * 10;
          const kinds = view.annotations.map((a, n) => {
            const without = draw(view.annotations.filter((_, i) => i !== n));
            const b = a.kind === 'Spotlight' ? { x: 0, y: 0, width: base.width, height: base.height } : painter.bounds(measure, a, base.width, base.height);
            const left = Math.max(0, Math.floor(b.x - margin));
            const top = Math.max(0, Math.floor(b.y - margin));
            const right = Math.min(base.width, Math.ceil(b.x + b.width + margin));
            const bottom = Math.min(base.height, Math.ceil(b.y + b.height + margin));
            let own = 0;
            let changed = 0;
            let mismatched = 0;
            for (let y = top; y < bottom; y++) {
              for (let x = left; x < right; x++) {
                const i = (y * base.width + x) * 4;
                const byEditor = distance(drawn, without, i) > 32;
                if (byEditor) {
                  own++;
                }

                if (byEditor || distance(served, without, i) > 32) {
                  changed++;
                  if (distance(drawn, served, i) > 32) {
                    mismatched++;
                  }
                }
              }
            }

            return { kind: a.kind, own: own, mismatch: changed ? mismatched / changed : 1 };
          });
          return { width: reader.width, height: reader.height, drawn: compare(drawn, served), annotated: compare(plain, served), kinds: kinds };
        }
        """;

    /// <summary>Where a point of the screenshot (in its own pixels) is on the page, in the image editor's canvas.</summary>
    private static async Task<Func<float, float, (float X, float Y)>> CanvasPointsAsync(ILocator modal)
    {
        var box = await modal.Locator(".canvas-container").BoundingBoxAsync();
        box.Should().NotBeNull();
        var scale = box!.Width / ImageWidth;
        return (x, y) => (box.X + (x * scale), box.Y + (y * scale));
    }

    private static async Task<string?> ImageKeyAsync(NabuServer server, Guid stepId)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Steps
            .Where(s => s.Id == stepId).Select(s => s.ImageBlobKey).SingleAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Section_headings_are_renamed_and_removed_in_place_and_steps_still_move_past_them()
    {
        // GEN-06 and EDT-08 (ADR 0033): headings are rows of the list; only steps are numbered.
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedSectionedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        var headings = page.Locator(".section-card");
        await Assertions.Expect(headings).ToHaveCountAsync(2);
        await Assertions.Expect(page.Locator(".step-card:not(.section-card) .step-number")).ToHaveTextAsync(["1", "2", "3"]);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 2 }).GetByRole(AriaRole.Textbox, new() { Name = "Section title" })).ToHaveCountAsync(2);
        await Assertions.Expect(headings.First.Locator("input.section-title")).ToHaveValueAsync("Checkout");

        // Rename in place, autosaved like step text.
        await headings.First.Locator("input.section-title").FillAsync("Check out and pay");
        await page.Keyboard.PressAsync("Tab");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        // EDT-02: a step still drags, also past a heading: the payment step moves up into the first section.
        await DragAboveAsync(page, Card(page, guide.Steps[2]), Card(page, guide.Steps[1]));
        await Assertions.Expect(page.Locator(".step-card:not(.section-card) .step-number")).ToHaveTextAsync(["1", "2", "3"]);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await StepIdsAsync(page)).Should().Equal(guide.Checkout, guide.Steps[0], guide.Steps[2], guide.Steps[1], guide.Payment);

        // Remove a heading: Undo brings it back; a second remove sticks. Steps are never removed with it.
        await headings.Nth(1).GetByRole(AriaRole.Button, new() { Name = "Remove section heading" }).ClickAsync();
        await Assertions.Expect(headings).ToHaveCountAsync(1);
        await page.GetByRole(AriaRole.Button, new() { Name = "Undo" }).ClickAsync();
        await Assertions.Expect(headings).ToHaveCountAsync(2);
        await headings.Nth(1).GetByRole(AriaRole.Button, new() { Name = "Remove section heading" }).ClickAsync();
        await Assertions.Expect(headings).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator(".step-card:not(.section-card)")).ToHaveCountAsync(3);
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");

        await page.ReloadAsync();
        (await StepIdsAsync(page)).Should().Equal(guide.Checkout, guide.Steps[0], guide.Steps[2], guide.Steps[1]);
        await Assertions.Expect(page.Locator(".section-card input.section-title")).ToHaveValueAsync("Check out and pay");
        await Assertions.Expect(page.Locator(".step-card:not(.section-card) .step-number")).ToHaveTextAsync(["1", "2", "3"]);

        await Browser.CaptureAsync(page, "editor-sections");
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}");
        await Assertions.Expect(page.Locator("h2.guide-section")).ToHaveTextAsync(["Check out and pay"]);
        await Assertions.Expect(page.Locator("ol.guide-steps > li .step-number")).ToHaveTextAsync(["1", "2", "3"]);
        await Browser.CaptureAsync(page, "viewer-sections");

        // BRD-06: headings take their colours from Bootstrap's variables, so a dark device gets readable ones.
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        await Assertions.Expect(page.Locator("html")).ToHaveAttributeAsync("data-bs-theme", "dark");
        (await page.Locator(".section-card input.section-title").EvaluateAsync<bool>("e => getComputedStyle(e).color === getComputedStyle(document.body).color")).Should().BeTrue();
        await Browser.CaptureAsync(page, "dark-editor-sections");
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}");
        (await page.Locator("h2.guide-section").EvaluateAsync<bool>("e => getComputedStyle(e).color === getComputedStyle(document.body).color")).Should().BeTrue();
        await Browser.CaptureAsync(page, "dark-viewer-sections");
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    /// <summary>
    /// EDT-08: a heading's toggle collapses its section with the keyboard or the mouse: the rows under it are hidden and
    /// the button says so (aria-expanded). Which sections are collapsed is the person's own, kept by the browser for the
    /// guide, so a reload keeps it; a collapsed heading dragged elsewhere takes its rows with it, and a step added under
    /// a collapsed heading opens it again.
    /// </summary>
    [Fact]
    public async Task EDT08_sections_collapse_with_their_toggle_and_stay_collapsed_after_a_reload()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var guide = await SeedSectionedGuideAsync(server, TestAccount.Owner.Email);
        await page.GotoAsync($"{server.BaseUrl}/guides/{guide.Id}/edit");
        ILocator Toggle(Guid heading) => Card(page, heading).GetByRole(AriaRole.Button, new() { Name = "Steps of this section" });
        Task<string?> StoredAsync() => page.EvaluateAsync<string?>($"() => localStorage.getItem('nabu.editor.collapsed.{guide.Id}')");
        await Assertions.Expect(Toggle(guide.Checkout)).ToHaveAttributeAsync("aria-expanded", "true");

        // With the keyboard: the first section's steps are hidden, the second's are not, and the numbers stay.
        await Toggle(guide.Checkout).FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(Toggle(guide.Checkout)).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(Toggle(guide.Checkout)).ToBeFocusedAsync();
        await Assertions.Expect(Card(page, guide.Steps[0])).ToBeHiddenAsync();
        await Assertions.Expect(Card(page, guide.Steps[1])).ToBeHiddenAsync();
        await Assertions.Expect(Card(page, guide.Steps[2])).ToBeVisibleAsync();
        await Assertions.Expect(Card(page, guide.Checkout).Locator(".section-hidden-count")).ToHaveTextAsync("2 items hidden");
        await Assertions.Expect(Card(page, guide.Steps[2]).Locator(".step-number")).ToHaveTextAsync("3");
        await Browser.CaptureAsync(page, "editor-collapsed-section");

        // Kept by this browser for this guide, not saved with it: a reload keeps it.
        (await StoredAsync()).Should().Be($"[\"{guide.Checkout}\"]");
        await page.ReloadAsync();
        await Assertions.Expect(Toggle(guide.Checkout)).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(Card(page, guide.Steps[0])).ToBeHiddenAsync();

        // With the mouse, the second section too; dragged above the first, it takes its hidden step with it.
        await Toggle(guide.Payment).ClickAsync();
        await Assertions.Expect(Toggle(guide.Payment)).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(Card(page, guide.Steps[2])).ToBeHiddenAsync();
        await DragAboveAsync(page, Card(page, guide.Payment), Card(page, guide.Checkout));
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await StepIdsAsync(page)).Should().Equal(guide.Payment, guide.Steps[2], guide.Checkout, guide.Steps[0], guide.Steps[1]);
        await Assertions.Expect(Card(page, guide.Steps[2])).ToBeHiddenAsync();
        await Assertions.Expect(Card(page, guide.Steps[2]).Locator(".step-number")).ToHaveTextAsync("1");

        // A step added under a collapsed heading opens its section and gets the focus.
        await Card(page, guide.Checkout).GetByRole(AriaRole.Button, new() { Name = "More actions" }).ClickAsync();
        await Card(page, guide.Checkout).GetByRole(AriaRole.Button, new() { Name = "Add step below" }).ClickAsync();
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(6);
        await Assertions.Expect(Toggle(guide.Checkout)).ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(Card(page, guide.Steps[0])).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".step-card").Nth(3).Locator(".ql-editor")).ToBeFocusedAsync();
        await Assertions.Expect(Toggle(guide.Payment)).ToHaveAttributeAsync("aria-expanded", "false");
        await Assertions.Expect(Status(page)).ToHaveAttributeAsync("data-state", "saved");
        (await StoredAsync()).Should().Be($"[\"{guide.Payment}\"]");

        // In dark mode: the reload keeps the second section collapsed; opening it shows its step.
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await page.ReloadAsync();
        await Assertions.Expect(Toggle(guide.Payment)).ToHaveAttributeAsync("aria-expanded", "false");
        await Browser.CaptureAsync(page, "dark-editor-collapsed-section");
        await Toggle(guide.Payment).ClickAsync();
        await Assertions.Expect(Toggle(guide.Payment)).ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(Card(page, guide.Steps[2])).ToBeVisibleAsync();
        (await StoredAsync()).Should().BeNull();
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task A_guide_with_fifty_steps_opens_in_the_editor_in_under_two_seconds()
    {
        var server = fixture.Server;
        var page = await _browser.Context.NewPageAsync();
        await WebFlows.CreateOwnerOrSignInAsync(page, server, TestAccount.Owner);
        var id = await SeedLongGuideAsync(server, TestAccount.Owner.Email, 50);
        var url = $"{server.BaseUrl}/guides/{id}/edit";

        // Once to warm up the server (first-request compilation is not what NFR-02 is about), then timed.
        await page.GotoAsync(url);
        await Assertions.Expect(page.Locator(".step-card")).ToHaveCountAsync(50);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await Assertions.Expect(page.Locator(".step-card .ql-editor")).ToHaveCountAsync(50);
        await Assertions.Expect(page.Locator(".step-card").Nth(49).Locator(".step-number")).ToHaveTextAsync("50");
        timer.Stop();
        TestContext.Current.TestOutputHelper?.WriteLine($"50 steps opened in {timer.ElapsedMilliseconds} ms");

        timer.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "NFR-02: a guide with 50 steps opens in the editor in under 2 s");
        _browser.ConsoleErrors.Should().BeEmpty();
    }

    private static ILocator Status(IPage page) => page.Locator("#save-status");

    private static ILocator Card(IPage page, Guid stepId) => page.Locator($".step-card[data-step-id='{stepId}']");

    private static async Task<List<Guid>> StepIdsAsync(IPage page) =>
        [.. (await page.Locator(".step-card").EvaluateAllAsync<string[]>("cards => cards.map(c => c.dataset.stepId)")).Select(Guid.Parse)];

    private static async Task<JsonElement> EditorDataAsync(IPage page) =>
        JsonDocument.Parse(await page.Locator("#editor-data").TextContentAsync() ?? "{}").RootElement;

    private static ImageRect Rect(JsonElement r) =>
        new(r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32(), r.GetProperty("width").GetInt32(), r.GetProperty("height").GetInt32());

    /// <summary>Drags <paramref name="card"/> by its handle above <paramref name="target"/>, as a person would with the mouse.</summary>
    private static async Task DragAboveAsync(IPage page, ILocator card, ILocator target)
    {
        await target.ScrollIntoViewIfNeededAsync();
        await page.EvaluateAsync("() => window.scrollBy(0, 200)");
        var handle = await card.Locator(".step-handle").BoundingBoxAsync();
        var above = await target.BoundingBoxAsync();
        var start = (X: handle!.X + (handle.Width / 2), Y: handle.Y + (handle.Height / 2));
        await page.Mouse.MoveAsync(start.X, start.Y);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(start.X, start.Y - 10, new() { Steps = 3 });
        await page.Mouse.MoveAsync(start.X, above!.Y + 5, new() { Steps = 20 });
        await page.Mouse.UpAsync();
    }

    /// <summary>A guide with two screenshots (the first with a highlight) and two text steps, owned by the account.</summary>
    private static async Task<(Guid Id, Guid[] Steps)> SeedGuideAsync(NabuServer server, string ownerEmail)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NabuDbContext>();
        var owner = await db.Users.Where(u => u.Email == ownerEmail).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        var workspace = await db.WorkspaceMembers.Where(m => m.UserId == owner).Select(m => m.WorkspaceId).FirstAsync(TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, TestContext.Current.CancellationToken);
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = "Expenses", SourceDomain = "expenses.example.com", CreatedUtc = now, UpdatedUtc = now };

        async Task<Step> ImageStepAsync(int order, string text, SKColor colour, StepView view)
        {
            var image = await services.GetRequiredService<IImageProcessor>()
                .ProcessAsync(new MemoryStream(TestData.Screenshot(colour, ImageWidth, ImageHeight)), new ImageProcessingOptions { Lossless = true }, TestContext.Current.CancellationToken);
            var key = await services.GetRequiredService<ContentStore>().StoreAsync(image.Data, "webp", TestContext.Current.CancellationToken);
            return new Step
            {
                GuideId = guide.Id,
                SortOrder = order,
                ActionType = StepActionType.Click,
                InstructionHtml = $"<p>{text}</p>",
                InstructionText = text,
                ImageBlobKey = key,
                ImageWidth = image.Width,
                ImageHeight = image.Height,
                ViewJson = view.ToJson(),
                CreatedUtc = now,
                UpdatedUtc = now,
            };
        }

        Step TextStep(int order, string text) => new()
        {
            GuideId = guide.Id,
            SortOrder = order,
            ActionType = StepActionType.Manual,
            InstructionHtml = $"<p>{text}</p>",
            InstructionText = text,
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        guide.Steps.Add(await ImageStepAsync(0, "Click New expense", SKColors.CornflowerBlue, new StepView { Highlight = Highlight }));
        guide.Steps.Add(TextStep(1, "Wait for the receipt to upload."));
        guide.Steps.Add(await ImageStepAsync(2, "Click Submit", SKColors.Goldenrod, StepView.Default));
        guide.Steps.Add(TextStep(3, "Close the window."));
        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (guide.Id, [.. guide.Steps.Select(s => s.Id)]);
    }

    /// <summary>GEN-06: heading "Checkout", two text steps, heading "Payment", one text step; owned by the account.</summary>
    private static async Task<(Guid Id, Guid Checkout, Guid Payment, Guid[] Steps)> SeedSectionedGuideAsync(NabuServer server, string ownerEmail)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NabuDbContext>();
        var owner = await db.Users.Where(u => u.Email == ownerEmail).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        var workspace = await db.WorkspaceMembers.Where(m => m.UserId == owner).Select(m => m.WorkspaceId).FirstAsync(TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, TestContext.Current.CancellationToken);
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = "Ordering", CreatedUtc = now, UpdatedUtc = now };
        string[] texts = ["Checkout", "Open the basket", "Check the total", "Payment", "Pay with the company card"];
        foreach (var (text, index) in texts.Select((t, i) => (t, i)))
        {
            guide.Steps.Add(new Step
            {
                GuideId = guide.Id,
                SortOrder = index,
                Kind = text is "Checkout" or "Payment" ? StepKind.Section : StepKind.Step,
                ActionType = StepActionType.Manual,
                InstructionHtml = $"<p>{text}</p>",
                InstructionText = text,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }

        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var rows = guide.Steps.ToList();
        return (guide.Id, rows[0].Id, rows[3].Id, [rows[1].Id, rows[2].Id, rows[4].Id]);
    }

    /// <summary>A guide of <paramref name="count"/> steps with screenshots (they share one image blob: test data only).</summary>
    private static async Task<Guid> SeedLongGuideAsync(NabuServer server, string ownerEmail, int count)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NabuDbContext>();
        var owner = await db.Users.Where(u => u.Email == ownerEmail).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        var workspace = await db.WorkspaceMembers.Where(m => m.UserId == owner).Select(m => m.WorkspaceId).FirstAsync(TestContext.Current.CancellationToken);
        var now = DateTime.UtcNow;
        var folder = await services.GetRequiredService<FolderService>().EnsurePersonalFolderAsync(workspace, owner, TestContext.Current.CancellationToken);
        var guide = new Guide { WorkspaceId = workspace, OwnerId = owner, FolderId = folder, Title = "A long process", CreatedUtc = now, UpdatedUtc = now };
        var image = await services.GetRequiredService<IImageProcessor>()
            .ProcessAsync(new MemoryStream(TestData.Screenshot(SKColors.Teal, 1280, 800)), new ImageProcessingOptions { Lossless = true }, TestContext.Current.CancellationToken);
        var key = await services.GetRequiredService<ContentStore>().StoreAsync(image.Data, "webp", TestContext.Current.CancellationToken);
        for (var i = 0; i < count; i++)
        {
            var text = $"Do part {i + 1} of the process, then check the <strong>result</strong>";
            guide.Steps.Add(new Step
            {
                GuideId = guide.Id,
                SortOrder = i,
                ActionType = StepActionType.Click,
                InstructionHtml = $"<p>{text}</p>",
                InstructionText = text,
                ImageBlobKey = key,
                ImageWidth = image.Width,
                ImageHeight = image.Height,
                ViewJson = new StepView { Highlight = new ImageRect(100 + i, 200, 180, 40) }.ToJson(),
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }

        db.Guides.Add(guide);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return guide.Id;
    }
}
