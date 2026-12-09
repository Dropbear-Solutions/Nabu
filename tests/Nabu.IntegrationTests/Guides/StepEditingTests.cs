using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Media;
using Nabu.IntegrationTests.Infrastructure;
using SkiaSharp;

namespace Nabu.IntegrationTests.Guides;

/// <summary>
/// EDT-01 to EDT-05, IMG-01 to IMG-03, IMG-08 and PRV-02 through the step API the editor autosaves with: every change
/// is checked, sanitised and saved with optimistic concurrency, and never reaches a step of another guide.
/// </summary>
public sealed class StepEditingTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private TestBrowser Ed => app.Browser(GuideFixture.Ed);

    [Fact]
    public async Task Step_text_is_sanitised_saved_and_touches_the_guide()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Text editing");
        var before = await GetGuideAsync(seeded.Id);
        await GuideData.ExecuteAsync(app.Factory, db => db.Steps.Where(s => s.Id == seeded.ImageStepId).ExecuteUpdateAsync(set => set.SetProperty(s => s.NeedsReview, true), TestContext.Current.CancellationToken));
        var step = (await GetGuideAsync(seeded.Id)).Steps[0];

        var change = await PatchStepAsync(seeded.Id, step.Id, new
        {
            rowVersion = step.RowVersion,
            instructionHtml = "<p>Click <strong>Save</strong> and <code>Ctrl+S</code><script>alert(1)</script> <a href=\"javascript:alert(1)\">here</a></p><ul><li>one</li></ul>",
        });

        change.Step!.InstructionHtml.Should().Be("<p>Click <strong>Save</strong> and <code>Ctrl+S</code> <a rel=\"noopener noreferrer nofollow\" target=\"_blank\">here</a></p><ul><li>one</li></ul>");
        change.Step.RowVersion.Should().NotBe(step.RowVersion);
        change.Steps.Select(s => s.Id).Should().Equal(seeded.ImageStepId, seeded.TextStepId);
        var stored = await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().SingleAsync(s => s.Id == step.Id, TestContext.Current.CancellationToken));
        stored.InstructionText.Should().Be("Click Save and Ctrl+S here\none");
        stored.NeedsReview.Should().BeFalse("a person has now looked at the text");

        // The guide moves to the top of the library, and the editor learns its new row version.
        var after = await GetGuideAsync(seeded.Id);
        after.RowVersion.Should().Be(change.GuideRowVersion).And.NotBe(before.RowVersion);
        var updated = await GuideData.QueryAsync(app.Factory, db => db.Guides.Where(g => g.Id == seeded.Id).Select(g => g.UpdatedUtc).SingleAsync(TestContext.Current.CancellationToken));
        updated.Should().BeAfter(DateTime.UtcNow.AddMinutes(-1));
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{seeded.Id}", new { rowVersion = change.GuideRowVersion, title = "Text editing, saved" }))
            .StatusCode.Should().Be(HttpStatusCode.OK, "the returned guide row version is current");
    }

    [Fact]
    public async Task A_stale_row_version_is_a_conflict_and_changes_nothing()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Conflicts");
        var guide = await GetGuideAsync(seeded.Id);
        var image = guide.Steps[0];
        var text = guide.Steps[1];

        await PatchStepAsync(seeded.Id, image.Id, new { rowVersion = image.RowVersion, instructionHtml = "<p>First save</p>" });

        // Another step saves independently (EDT-05: per-step concurrency)...
        await PatchStepAsync(seeded.Id, text.Id, new { rowVersion = text.RowVersion, instructionHtml = "<p>Other step</p>" });

        // ...but the same step with the row version from before the first save is refused.
        var stale = await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{seeded.Id}/steps/{image.Id}", new { rowVersion = image.RowVersion, instructionHtml = "<p>Overwrite</p>" });
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("Someone else changed this");
        (await GetGuideAsync(seeded.Id)).Steps[0].InstructionHtml.Should().Be("<p>First save</p>");

        // The guide's own fields use the guide's row version, which every step change moves on.
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{seeded.Id}", new { rowVersion = guide.RowVersion, title = "Stale" }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Requests_without_a_valid_row_version_or_with_bad_input_are_refused()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Validation");
        var guide = await GetGuideAsync(seeded.Id);
        var image = guide.Steps[0];
        var text = guide.Steps[1];
        var url = $"/api/v1/guides/{seeded.Id}/steps";

        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/{image.Id}", new { instructionHtml = "<p>x</p>" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/{image.Id}", new { rowVersion = "bm90LWEtcm93dmVyc2lvbg==", instructionHtml = "<p>x</p>" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/{image.Id}", new { rowVersion = image.RowVersion, instructionHtml = new string('a', Step.InstructionMaxLength + 1) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/{image.Id}", new { rowVersion = image.RowVersion, view = new[] { 1, 2 } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var tooManyBlurs = Enumerable.Range(0, StepView.MaxBlurs + 1).Select(i => new { x = i, y = i, width = 5, height = 5 }).ToArray();
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/{image.Id}", new { rowVersion = image.RowVersion, view = new { blurs = tooManyBlurs } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var noImage = await Ed.SendJsonAsync(HttpMethod.Patch, $"{url}/{text.Id}", new { rowVersion = text.RowVersion, view = new { crop = new { x = 0, y = 0, width = 50, height = 50 } } });
        noImage.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await noImage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("This step has no image.");
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"{url}/{image.Id}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Ed.SendJsonAsync(HttpMethod.Put, $"{url}/order", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var unchanged = await GetGuideAsync(seeded.Id);
        unchanged.Steps.Select(s => s.RowVersion).Should().Equal(guide.Steps.Select(s => s.RowVersion));
    }

    [Fact]
    public async Task Image_layers_are_saved_on_the_original_and_baked_into_what_readers_see()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Layers");
        await app.Factory.ShareAsync(seeded.Id, GuideFixture.Vic, SharePermission.View);
        var step = (await GetGuideAsync(seeded.Id)).Steps[0];
        var original = await ReadBlobAsync(seeded.ImageKey);
        var newSecret = new ImageRect(220, 120, 120, 40);

        // IMG-01 moves and resizes the highlight, IMG-02 crops (rectangles are clamped to the image), PRV-02 blurs.
        var change = await PatchStepAsync(seeded.Id, step.Id, new
        {
            rowVersion = step.RowVersion,
            view = new
            {
                highlight = new { x = 300, y = 250, width = 200, height = 100 },
                highlightVisible = true,
                crop = new { x = -20, y = 0, width = 400, height = 200 },
                blurs = new[] { GuideData.Secret, newSecret },
            },
        });

        change.Step!.View!.Highlight.Should().Be(new ImageRect(300, 250, 100, 50));
        change.Step.View.Crop.Should().Be(new ImageRect(0, 0, 380, 200));
        change.Step.View.Blurs.Should().Equal(GuideData.Secret, newSecret);
        change.Step.Image!.Original.Should().BeTrue("IMG-08: editors keep working on the untouched original");
        var stored = await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().SingleAsync(s => s.Id == step.Id, TestContext.Current.CancellationToken));
        stored.ImageBlobKey.Should().Be(seeded.ImageKey);
        (await ReadBlobAsync(seeded.ImageKey)).Should().Equal(original, "the original is never rewritten");
        GuideData.SecretDetail(original).Should().BeGreaterThan(200);

        // GEN-07: the renditions are rebuilt in the background...
        (await app.Factory.RunJobsAsync()).Should().BeGreaterThan(0);
        var renditions = await app.Factory.RenditionsAsync(step.Id);
        renditions.Should().NotBeEmpty().And.OnlyContain(r => r.Width <= 380);

        // ...and a reader gets the crop with both regions destroyed.
        var vic = app.Browser(GuideFixture.Vic);
        var location = TestBrowser.Location(await vic.GetAsync($"/guides/{seeded.Id}/steps/{step.Id}/image"));
        var flattened = await (await vic.GetAsync(location)).Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        using var bitmap = SKBitmap.Decode(flattened);
        (bitmap.Width, bitmap.Height).Should().Be((380, 200));
        GuideData.SecretDetail(flattened).Should().BeLessThan(40);

        var viewer = await vic.OpenAsync($"/guides/{seeded.Id}");
        var img = viewer.QuerySelector("img.step-image")!;
        (img.GetAttribute("width"), img.GetAttribute("height")).Should().Be(("380", "200"));
        img.ClassList.Should().Contain("is-zoomed", "IMG-02: a crop is shown enlarged to the width of the guide");

        // Hiding the highlight keeps its place, so it can be shown again.
        var hidden = await PatchStepAsync(seeded.Id, step.Id, new { rowVersion = change.Step.RowVersion, view = new { highlight = new { x = 300, y = 250, width = 100, height = 50 }, highlightVisible = false } });
        hidden.Step!.View!.HighlightVisible.Should().BeFalse();
        hidden.Step.View.Highlight.Should().NotBeNull();
        hidden.Step.View.Crop.Should().BeNull();
        hidden.Step.View.Blurs.Should().BeEmpty();
    }

    [Fact]
    public async Task Annotations_are_layers_checked_by_the_server_and_drawn_into_what_readers_see()
    {
        // IMG-04 to IMG-07 (ADR 0055): annotations are layers like the others. The server keeps only what each kind
        // draws, cleans text, replaces a colour that is not one and clamps everything to the screenshot.
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Annotations");
        await app.Factory.ShareAsync(seeded.Id, GuideFixture.Vic, SharePermission.View);
        var step = (await GetGuideAsync(seeded.Id)).Steps[0];
        var original = await ReadBlobAsync(seeded.ImageKey);
        var vic = app.Browser(GuideFixture.Vic);
        using var before = await ReaderImageAsync(vic, seeded.Id, step.Id);
        var rectangle = Guid.NewGuid();
        var label = Guid.NewGuid();
        var badge = Guid.NewGuid();

        var change = await PatchStepAsync(seeded.Id, step.Id, new
        {
            rowVersion = step.RowVersion,
            view = new
            {
                version = 2,
                highlight = new { x = 250, y = 200, width = 80, height = 30 },
                highlightVisible = false,
                blurs = new[] { GuideData.Secret },
                annotations = new object[]
                {
                    new { id = rectangle, kind = "Rectangle", box = new { x = 220, y = 120, width = 400, height = 60 }, color = "#dc2626", size = "Large", text = "dropped" },
                    new { id = label, kind = "Text", box = new { x = 240, y = 230, width = 1, height = 1 }, text = "  Check\u0007 the total \r\nline 2\nline 3\nline 4\nline 5\nsixth line", color = "#2563EB" },
                    new { id = badge, kind = "Badge", points = new[] { new { x = 60, y = 250 }, new { x = 1, y = 1 } }, number = 3, color = "red", highContrast = true },
                    new { id = Guid.NewGuid(), kind = "Line", points = new[] { new { x = 10, y = 10 }, new { x = 10, y = 10 } } },
                    new { id = Guid.NewGuid(), kind = "Text", box = new { x = 10, y = 10, width = 1, height = 1 }, text = " \t " },
                },
            },
        });

        var view = change.Step!.View!;
        view.Version.Should().Be(StepView.CurrentVersion);
        view.Annotations.Should().BeEquivalentTo(
            new Annotation[]
            {
                new(rectangle, AnnotationKind.Rectangle, Box: new ImageRect(220, 120, 180, 60), Color: "#DC2626", Size: AnnotationSize.Large),
                new(label, AnnotationKind.Text, Box: new ImageRect(240, 230, 1, 1), Text: "Check  the total\nline 2\nline 3\nline 4\nline 5", Color: "#2563EB"),
                new(badge, AnnotationKind.Badge, Points: [new ImagePoint(60, 250)], Number: 3, HighContrast: true),
            },
            o => o.ComparingByMembers<Annotation>().WithStrictOrdering(),
            "a line of one point and a label with no text draw nothing, so they are dropped");
        (await ReadBlobAsync(seeded.ImageKey)).Should().Equal(original, "annotations are layers: the screenshot is never rewritten");

        // Readers get them drawn in, over the blur; the editor's image has none of them, so they stay editable.
        (await app.Factory.RunJobsAsync()).Should().BeGreaterThan(0);
        using var after = await ReaderImageAsync(vic, seeded.Id, step.Id);
        var edge = new ImageRect(230, 118, 160, 4); // the top of the rectangle, 4.8 pixels thick when large
        Redness(before, edge).Should().Be(0);
        Redness(after, edge).Should().BeGreaterThan(0.95, "the rectangle is drawn in red");
        Distance(before.GetPixel(50, 250), SKColors.White).Should().BeLessThan(8);
        Distance(after.GetPixel(50, 250), SKColor.Parse(AnnotationStyle.DefaultColor)).Should().BeLessThan(8, "the badge is filled with the default colour, as its own was not one");
        var editable = TestBrowser.Location(await Ed.GetAsync($"/guides/{seeded.Id}/steps/{step.Id}/editable"));
        using var editorImage = SKBitmap.Decode(await (await Ed.GetAsync(editable)).Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Redness(editorImage, edge).Should().Be(0, "the editor draws annotations over its image itself");

        // Over the limit is refused, and changes nothing.
        var tooMany = Enumerable.Range(0, StepView.MaxAnnotations + 1).Select(i => new { id = Guid.NewGuid(), kind = "Badge", points = new[] { new { x = i, y = i } }, number = 1 }).ToArray();
        var refused = await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{seeded.Id}/steps/{step.Id}", new { rowVersion = change.Step.RowVersion, view = new { annotations = tooMany } });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var scribbles = Enumerable.Range(0, 20)
            .Select(i => new { id = Guid.NewGuid(), kind = "Freehand", points = Enumerable.Range(0, 400).Select(j => new { x = j, y = (i * 10) + (j % 7) }).ToArray() })
            .ToArray();
        var tooLarge = await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{seeded.Id}/steps/{step.Id}", new { rowVersion = change.Step.RowVersion, view = new { annotations = scribbles } });
        tooLarge.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await tooLarge.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("too large to save");
        var hugeText = new { id = Guid.NewGuid(), kind = "Text", box = new { x = 1, y = 1, width = 1, height = 1 }, text = new string('a', (Annotation.MaxTextLength * 2) + 1) };
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{seeded.Id}/steps/{step.Id}", new { rowVersion = change.Step.RowVersion, view = new { annotations = new[] { hugeText } } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await GetGuideAsync(seeded.Id)).Steps[0].View!.Annotations.Should().HaveCount(3);

        // Text a little over the limit (line breaks and spaces that cleaning removes) is cut to it.
        var longText = hugeText with { text = new string('a', Annotation.MaxTextLength + 20) };
        var cut = await PatchStepAsync(seeded.Id, step.Id, new { rowVersion = change.Step.RowVersion, view = new { annotations = new[] { longText } } });
        cut.Step!.View!.Annotations.Should().ContainSingle().Which.Text.Should().HaveLength(Annotation.MaxTextLength);
    }

    /// <summary>The share of pixels in <paramref name="area"/> that are clearly red.</summary>
    private static double Redness(SKBitmap bitmap, ImageRect area)
    {
        var red = 0;
        for (var x = area.X; x < area.Right; x++)
        {
            for (var y = area.Y; y < area.Bottom; y++)
            {
                var pixel = bitmap.GetPixel(x, y);
                red += pixel.Red > 180 && pixel.Green < 90 && pixel.Blue < 90 ? 1 : 0;
            }
        }

        return (double)red / (area.Width * area.Height);
    }

    private static int Distance(SKColor a, SKColor b) =>
        Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue)));

    /// <summary>The full-size image a reader gets for the step (lossless).</summary>
    private static async Task<SKBitmap> ReaderImageAsync(TestBrowser reader, Guid guideId, Guid stepId)
    {
        var location = TestBrowser.Location(await reader.GetAsync($"/guides/{guideId}/steps/{stepId}/image"));
        return SKBitmap.Decode(await (await reader.GetAsync(location)).Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Manual_steps_are_added_where_asked()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Adding steps");
        var url = $"/api/v1/guides/{seeded.Id}/steps";

        var middle = await SendAsync(HttpMethod.Post, url, new { afterStepId = seeded.ImageStepId, instructionHtml = "<p>Check the <em>total</em><img src=x onerror=alert(1)></p>" }, HttpStatusCode.Created);
        var first = await SendAsync(HttpMethod.Post, url, new { afterStepId = (Guid?)null }, HttpStatusCode.Created);
        var last = await SendAsync(HttpMethod.Post, url, new { afterStepId = seeded.TextStepId }, HttpStatusCode.Created);

        middle.Step!.ActionType.Should().Be("Manual");
        middle.Step.InstructionHtml.Should().Be("<p>Check the <em>total</em></p>");
        middle.Step.Image.Should().BeNull();
        first.Step!.InstructionHtml.Should().BeEmpty();
        last.Steps.Select(s => s.Id).Should().Equal(first.Step.Id, seeded.ImageStepId, middle.Step.Id, seeded.TextStepId, last.Step!.Id);
        last.Steps.Select(s => s.Number).Should().Equal(1, 2, 3, 4, 5);
        last.Step.Number.Should().Be(5);

        var guide = await GetGuideAsync(seeded.Id);
        guide.Steps.Select(s => s.Id).Should().Equal(last.Steps.Select(s => s.Id));
        guide.Steps.Select(s => s.RowVersion).Should().Equal(last.Steps.Select(s => s.RowVersion), "the answer carries every row version that changed");

        var gone = await Ed.SendJsonAsync(HttpMethod.Post, url, new { afterStepId = Guid.NewGuid() });
        gone.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_guide_stops_at_the_step_limit()
    {
        var id = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Full guide", steps: [.. Enumerable.Range(1, Guide.MaxSteps).Select(i => $"Step {i}")]);

        var response = await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{id}/steps", new { afterStepId = (Guid?)null });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain($"at most {Guide.MaxSteps} steps");
    }

    [Fact]
    public async Task Duplicating_copies_text_and_layers_and_shares_the_stored_image()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Duplicating");

        var copy = await SendAsync(HttpMethod.Post, $"/api/v1/guides/{seeded.Id}/steps/{seeded.ImageStepId}/duplicate", null, HttpStatusCode.Created);

        copy.Steps.Select(s => s.Id).Should().Equal(seeded.ImageStepId, copy.Step!.Id, seeded.TextStepId);
        copy.Step.InstructionHtml.Should().Be("<p>Click <strong>New expense</strong></p>");
        copy.Step.View.Should().BeEquivalentTo(new { Highlight = GuideData.SeededView.Highlight, Blurs = GuideData.SeededView.Blurs, Crop = (ImageRect?)null });
        var keys = await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().Where(s => s.GuideId == seeded.Id && s.ImageBlobKey != null).Select(s => s.ImageBlobKey!).ToListAsync(TestContext.Current.CancellationToken));
        keys.Should().HaveCount(2).And.AllBe(seeded.ImageKey, "ADR 0027: an image is stored once and shared; the clean-up keeps it while any step shows it");

        // ADR 0028: with the same layers the copy shows the same picture, so it shares the renditions too.
        await app.Factory.RunJobsAsync();
        (await app.Factory.RenditionsAsync(copy.Step.Id)).Select(r => r.BlobKey).Should().BeEquivalentTo((await app.Factory.RenditionsAsync(seeded.ImageStepId)).Select(r => r.BlobKey));
    }

    [Fact]
    public async Task A_deleted_step_disappears_everywhere_and_comes_back_where_it_was_on_undo()
    {
        var id = await app.Factory.CreateTextGuideAsync(GuideFixture.Ed, "Undo delete", steps: ["Open the ledger", "Find the zephyrine entry", "Close the ledger"]);
        var guide = await GetGuideAsync(id);
        var middle = guide.Steps[1];
        await app.Factory.ShareAsync(id, GuideFixture.Vic, SharePermission.View);
        await WaitUntilSearchFindsAsync("zephyrine", 1);

        var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/guides/{id}/steps/{middle.Id}?rowVersion={Uri.EscapeDataString(middle.RowVersion)}", null, HttpStatusCode.OK);

        deleted.Step.Should().BeNull();
        deleted.Steps.Select(s => s.Number).Should().Equal(1, 2);
        (await GetGuideAsync(id)).Steps.Select(s => s.Id).Should().Equal(guide.Steps[0].Id, guide.Steps[2].Id);
        (await app.Browser(GuideFixture.Vic).OpenAsync($"/guides/{id}")).Body!.TextContent.Should().NotContain("zephyrine");
        await WaitUntilSearchFindsAsync("zephyrine", 0);
        (await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{id}/steps/{middle.Id}", new { rowVersion = middle.RowVersion, instructionHtml = "<p>x</p>" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "a deleted step cannot be edited");

        var restored = await SendAsync(HttpMethod.Post, $"/api/v1/guides/{id}/steps/{middle.Id}/restore", null, HttpStatusCode.OK);

        restored.Steps.Select(s => s.Id).Should().Equal(guide.Steps.Select(s => s.Id));
        restored.Step!.Number.Should().Be(2);
        (await SendAsync(HttpMethod.Post, $"/api/v1/guides/{id}/steps/{middle.Id}/restore", null, HttpStatusCode.OK)).Steps.Should().HaveCount(3, "restoring twice is harmless");
        await WaitUntilSearchFindsAsync("zephyrine", 1);
    }

    [Fact]
    public async Task A_deleted_step_is_purged_once_it_can_no_longer_be_restored_and_its_images_once_nothing_shows_them()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Purge", uniqueImage: true);
        await app.Factory.FlattenedUrlAsync(seeded.ImageStepId, MediaAudience.ForUser(await app.Factory.UserIdAsync(GuideFixture.Ed)));
        var step = (await GetGuideAsync(seeded.Id)).Steps[0];
        var renditionKeys = (await app.Factory.RenditionsAsync(step.Id)).Select(r => r.BlobKey).ToList();
        renditionKeys.Should().NotBeEmpty();
        await SendAsync(HttpMethod.Delete, $"/api/v1/guides/{seeded.Id}/steps/{step.Id}?rowVersion={Uri.EscapeDataString(step.RowVersion)}", null, HttpStatusCode.OK);
        (await app.Factory.RunJobsAsync()).Should().BeGreaterThan(0, "re-rendering the thumbnail runs now");
        (await BlobExistsAsync(seeded.ImageKey)).Should().BeTrue("the step can still be restored");

        // An hour later the purge job is due.
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            await db.Steps.IgnoreQueryFilters().Where(s => s.Id == step.Id).ExecuteUpdateAsync(set => set.SetProperty(s => s.DeletedUtc, DateTime.UtcNow.AddHours(-2)), TestContext.Current.CancellationToken);
            await db.Jobs.Where(j => j.Type == PurgeDeletedStepJob.JobType).ExecuteUpdateAsync(set => set.SetProperty(j => j.RunAfterUtc, DateTime.UtcNow.AddMinutes(-1)), TestContext.Current.CancellationToken);
        });
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{seeded.Id}/steps/{step.Id}/restore")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the undo window has passed");
        await app.Factory.RunJobsAsync();
        (await GuideData.QueryAsync(app.Factory, db => db.Steps.IgnoreQueryFilters().AnyAsync(s => s.Id == step.Id, TestContext.Current.CancellationToken))).Should().BeFalse();

        // ADR 0027 and 0028: the files go once nothing has shown them for a day.
        await app.Factory.SweepImagesAsync(DateTime.UtcNow);
        (await BlobExistsAsync(seeded.ImageKey)).Should().BeTrue("unused files are kept for a grace period");
        await app.Factory.SweepImagesAsync(DateTime.UtcNow.AddDays(2));
        (await BlobExistsAsync(seeded.ImageKey)).Should().BeFalse();
        foreach (var key in renditionKeys)
        {
            (await BlobExistsAsync(key)).Should().BeFalse(key);
        }
    }

    [Fact]
    public async Task Steps_are_reordered_only_with_the_complete_current_list()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Reorder");
        var url = $"/api/v1/guides/{seeded.Id}/steps/order";

        var reordered = await SendAsync(HttpMethod.Put, url, new { stepIds = new[] { seeded.TextStepId, seeded.ImageStepId } }, HttpStatusCode.OK);

        reordered.Steps.Select(s => s.Id).Should().Equal(seeded.TextStepId, seeded.ImageStepId);
        (await GetGuideAsync(seeded.Id)).Steps.Select(s => s.Id).Should().Equal(seeded.TextStepId, seeded.ImageStepId);
        (await Ed.SendJsonAsync(HttpMethod.Put, url, new { stepIds = new[] { seeded.TextStepId } })).StatusCode.Should().Be(HttpStatusCode.Conflict, "a step is missing");
        (await Ed.SendJsonAsync(HttpMethod.Put, url, new { stepIds = new[] { seeded.TextStepId, seeded.ImageStepId, Guid.NewGuid() } })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Ed.SendJsonAsync(HttpMethod.Put, url, new { stepIds = new[] { seeded.TextStepId, seeded.TextStepId } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await GetGuideAsync(seeded.Id)).Steps.Select(s => s.Id).Should().Equal(seeded.TextStepId, seeded.ImageStepId);
    }

    [Fact]
    public async Task A_step_gets_a_new_image_from_an_upload_and_its_layers_start_again()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Images", uniqueImage: true);
        var guide = await GetGuideAsync(seeded.Id);

        // EDT-03: a text-only step gets a pasted image (any of PNG, JPEG or WebP; stored as WebP).
        var text = guide.Steps[1];
        var pasted = await UploadAsync(seeded.Id, text.Id, text.RowVersion, Png(320, 180), "image/png");
        pasted.StatusCode.Should().Be(HttpStatusCode.OK);
        var withImage = (await pasted.Content.ReadFromJsonAsync<StepChangeDto>(TestContext.Current.CancellationToken))!.Step!;
        withImage.Image!.Should().BeEquivalentTo(new { Width = 320, Height = 180, Original = true });
        withImage.View.Should().BeEquivalentTo(new { Highlight = (ImageRect?)null, Crop = (ImageRect?)null, Blurs = Array.Empty<ImageRect>() });

        // Replacing a screenshot drops its old layers (they described the old picture); the old file goes once unused.
        var image = guide.Steps[0];
        var replaced = await UploadAsync(seeded.Id, image.Id, image.RowVersion, Png(200, 100), "image/png");
        replaced.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().SingleAsync(s => s.Id == image.Id, TestContext.Current.CancellationToken));
        stored.ImageBlobKey.Should().NotBe(seeded.ImageKey).And.MatchRegex("^sha256/[0-9a-f]{64}\\.webp$");
        (stored.ImageWidth, stored.ImageHeight, stored.ViewJson).Should().Be((200, 100, null));
        await app.Factory.SweepImagesAsync(DateTime.UtcNow);
        await app.Factory.SweepImagesAsync(DateTime.UtcNow.AddDays(2));
        (await BlobExistsAsync(seeded.ImageKey)).Should().BeFalse();
        (await BlobExistsAsync(stored.ImageBlobKey!)).Should().BeTrue();

        // Not an image, no image, or a stale row version: refused, nothing stored.
        var current = (await GetGuideAsync(seeded.Id)).Steps[0];
        (await UploadAsync(seeded.Id, image.Id, current.RowVersion, "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "image/svg+xml")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await UploadAsync(seeded.Id, image.Id, current.RowVersion, [], "image/png")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await UploadAsync(seeded.Id, image.Id, image.RowVersion, Png(50, 50), "image/png")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().SingleAsync(s => s.Id == image.Id, TestContext.Current.CancellationToken))).ImageBlobKey.Should().Be(stored.ImageBlobKey);
    }

    [Fact]
    public async Task EDT06_a_replaced_or_removed_screenshot_comes_back_on_undo_only_through_the_servers_own_token()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Screenshot undo", uniqueImage: true);
        var guide = await GetGuideAsync(seeded.Id);
        var original = await StoredStepAsync(seeded.ImageStepId);
        var url = $"/api/v1/guides/{seeded.Id}/steps/{seeded.ImageStepId}/image/restore";

        // A screenshot added where there was none has nothing to come back to: no token.
        var added = await UploadAsync(seeded.Id, seeded.TextStepId, guide.Steps[1].RowVersion, Png(64, 64), "image/png");
        added.StatusCode.Should().Be(HttpStatusCode.OK);
        (await added.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken)).TryGetProperty("imageUndo", out _).Should().BeFalse();

        // Replacing answers with a sealed token for the screenshot it replaced; the token does not show the stored file.
        var replaced = await UploadAsync(seeded.Id, seeded.ImageStepId, guide.Steps[0].RowVersion, Png(200, 100), "image/png");
        replaced.StatusCode.Should().Be(HttpStatusCode.OK);
        var answer = await replaced.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken);
        var back = answer.GetProperty("imageUndo").GetString()!;
        back.Should().NotContain(seeded.ImageKey).And.NotContain("sha256");
        var pasted = await StoredStepAsync(seeded.ImageStepId);

        // Undo: the old screenshot comes back with its layers, and its blurs are in review again; the answer has the
        // token for the redo.
        var undone = await RestoreAsync(url, back, RowVersionOf(answer), HttpStatusCode.OK);
        var step = await StoredStepAsync(seeded.ImageStepId);
        (step.ImageBlobKey, step.ImageWidth, step.ImageHeight, step.ViewJson).Should().Be((original.ImageBlobKey, original.ImageWidth, original.ImageHeight, original.ViewJson));
        step.FlattenDueUtc.Should().BeAfter(DateTime.UtcNow, "PRV-07: blurred screenshots are reviewed before they are flattened");

        // Redo: the new screenshot again, without layers.
        var redone = await RestoreAsync(url, undone.GetProperty("imageUndo").GetString()!, RowVersionOf(undone), HttpStatusCode.OK);
        step = await StoredStepAsync(seeded.ImageStepId);
        (step.ImageBlobKey, step.ViewJson, step.FlattenDueUtc).Should().Be((pasted.ImageBlobKey, (string?)null, (DateTime?)null));

        // A token the server did not make, a changed one, none, or one made for another step brings nothing back.
        var rowVersion = RowVersionOf(redone);
        foreach (var forged in new[] { "pwned", back[..^6] + "AAAAAA", string.Empty, "sha256/" + new string('0', 64) + ".webp" })
        {
            await RestoreAsync(url, forged, rowVersion, HttpStatusCode.BadRequest);
        }

        var text = (await GetGuideAsync(seeded.Id)).Steps[1];
        await RestoreAsync($"/api/v1/guides/{seeded.Id}/steps/{text.Id}/image/restore", back, text.RowVersion, HttpStatusCode.BadRequest);
        var other = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Another guide's screenshot");
        var otherStep = (await GetGuideAsync(other.Id)).Steps[0];
        await RestoreAsync($"/api/v1/guides/{other.Id}/steps/{otherStep.Id}/image/restore", back, otherStep.RowVersion, HttpStatusCode.BadRequest);
        (await StoredStepAsync(otherStep.Id)).ImageBlobKey.Should().Be(other.ImageKey);

        // A stale row version is a conflict, as for any change.
        await RestoreAsync(url, back, RowVersionOf(answer), HttpStatusCode.Conflict);

        // Removing answers with a token too: undo puts the screenshot back.
        var removed = await Ed.SendJsonAsync(HttpMethod.Delete, $"/api/v1/guides/{seeded.Id}/steps/{seeded.ImageStepId}/image?rowVersion={Uri.EscapeDataString(rowVersion)}");
        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        var removal = await removed.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken);
        var brought = await RestoreAsync(url, removal.GetProperty("imageUndo").GetString()!, RowVersionOf(removal), HttpStatusCode.OK);
        (await StoredStepAsync(seeded.ImageStepId)).ImageBlobKey.Should().Be(pasted.ImageBlobKey);
        brought.TryGetProperty("imageUndo", out _).Should().BeFalse("the step had no screenshot to go back to");

        // Once the clean-up has deleted the old file (ADR 0027), its token brings nothing back.
        await app.Factory.SweepImagesAsync(DateTime.UtcNow);
        await app.Factory.SweepImagesAsync(DateTime.UtcNow.AddDays(2));
        (await BlobExistsAsync(seeded.ImageKey)).Should().BeFalse();
        await RestoreAsync(url, back, RowVersionOf(brought), HttpStatusCode.BadRequest);
        (await StoredStepAsync(seeded.ImageStepId)).ImageBlobKey.Should().Be(pasted.ImageBlobKey);
    }

    [Fact]
    public async Task A_step_of_another_guide_cannot_be_reached_through_this_guide()
    {
        var mine = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Mine");
        var other = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Other");
        var otherStep = (await GetGuideAsync(other.Id)).Steps[0];
        var url = $"/api/v1/guides/{mine.Id}/steps/{otherStep.Id}";

        (await Ed.SendJsonAsync(HttpMethod.Patch, url, new { rowVersion = otherStep.RowVersion, instructionHtml = "<p>x</p>" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.SendJsonAsync(HttpMethod.Delete, $"{url}?rowVersion={Uri.EscapeDataString(otherStep.RowVersion)}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/duplicate")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.SendJsonAsync(HttpMethod.Post, $"{url}/restore")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await UploadAsync(mine.Id, otherStep.Id, otherStep.RowVersion, Png(10, 10), "image/png")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Ed.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{mine.Id}/steps", new { afterStepId = otherStep.Id })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Ed.GetAsync($"/guides/{mine.Id}/steps/{otherStep.Id}/original")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await GetGuideAsync(other.Id)).Steps[0].RowVersion.Should().Be(otherStep.RowVersion);
        (await GetGuideAsync(mine.Id)).Steps.Should().HaveCount(2);
    }

    [Fact]
    public async Task People_who_can_only_read_a_guide_cannot_edit_it_and_shared_editors_can()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Shared editing");
        await app.Factory.ShareAsync(seeded.Id, GuideFixture.Vic, SharePermission.View);
        await app.Factory.ShareAsync(seeded.Id, GuideFixture.Eve, SharePermission.Edit);
        var step = (await GetGuideAsync(seeded.Id)).Steps[0];
        var vic = app.Browser(GuideFixture.Vic);
        var url = $"/api/v1/guides/{seeded.Id}/steps";

        (await vic.SendJsonAsync(HttpMethod.Patch, $"{url}/{step.Id}", new { rowVersion = step.RowVersion, instructionHtml = "<p>x</p>" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.SendJsonAsync(HttpMethod.Post, url, new { afterStepId = (Guid?)null })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.SendJsonAsync(HttpMethod.Put, $"{url}/order", new { stepIds = new[] { seeded.TextStepId, seeded.ImageStepId } })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.SendJsonAsync(HttpMethod.Delete, $"{url}/{step.Id}?rowVersion={Uri.EscapeDataString(step.RowVersion)}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.SendJsonAsync(HttpMethod.Post, $"{url}/{step.Id}/duplicate")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.GetAsync($"/guides/{seeded.Id}/edit")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await vic.GetAsync($"/guides/{seeded.Id}/steps/{step.Id}/editable")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "readers never get the editor's image");
        (await vic.GetAsync($"/guides/{seeded.Id}/steps/{step.Id}/original")).StatusCode.Should().Be(HttpStatusCode.NotFound, "PRV-07: only the workspace's Owners and Admins get the stored screenshot");
        (await GetGuideAsync(seeded.Id)).Steps[0].RowVersion.Should().Be(step.RowVersion);

        var eve = await app.Browser(GuideFixture.Eve).SendJsonAsync(HttpMethod.Patch, $"{url}/{step.Id}", new { rowVersion = step.RowVersion, instructionHtml = "<p>Eve was here</p>" });
        eve.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_editor_page_carries_the_guide_with_stable_editor_image_addresses()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Editor page");

        var response = await Ed.GetAsync($"/guides/{seeded.Id}/edit");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var page = await Ed.OpenAsync($"/guides/{seeded.Id}/edit");

        var json = System.Text.Json.JsonDocument.Parse(page.QuerySelector("script#editor-data")!.TextContent).RootElement;
        json.GetProperty("title").GetString().Should().Be("Editor page");
        var steps = json.GetProperty("steps").EnumerateArray().ToList();
        steps.Should().HaveCount(2);
        var url = steps[0].GetProperty("image").GetProperty("url").GetString();
        url.Should().StartWith($"/guides/{seeded.Id}/steps/{seeded.ImageStepId}/editable?v=", "a new version after each change reloads the image");
        steps[0].GetProperty("view").GetProperty("blurs").GetArrayLength().Should().Be(1);
        page.Body!.InnerHtml.Should().NotContain("/media/").And.NotContain(seeded.ImageKey);

        // PRV-07: the editor image's address redirects editors to a rendition with the blur baked in, signed for them only.
        var editable = await Ed.GetAsync(url!);
        editable.StatusCode.Should().Be(HttpStatusCode.Redirect);
        editable.Headers.CacheControl!.NoStore.Should().BeTrue();
        var location = TestBrowser.Location(editable);
        location.Should().StartWith("/media/renditions/").And.NotContain(seeded.ImageKey);
        GuideData.SecretDetail(await (await Ed.GetAsync(location)).Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Should().BeLessThan(10);
        (await app.Browser(GuideFixture.Eve).GetAsync(location)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The viewer links editors to the editor, and only editors.
        (await Ed.OpenAsync($"/guides/{seeded.Id}")).QuerySelector("#edit-guide")!.GetAttribute("href").Should().Be($"/guides/{seeded.Id}/edit");
        await app.Factory.ShareAsync(seeded.Id, GuideFixture.Vic, SharePermission.View);
        (await app.Browser(GuideFixture.Vic).OpenAsync($"/guides/{seeded.Id}")).QuerySelector("#edit-guide").Should().BeNull();
    }

    [Fact]
    public async Task Each_step_can_ask_the_extension_for_a_screenshot_and_says_how_to_get_it_when_it_is_not_there()
    {
        // EDT-10 (ADR 0076): "Capture for step N" in each step's menu; without the extension, a dialog says how to get it.
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Extension capture");
        var workspaceId = await GuideData.QueryAsync(app.Factory, db => db.Guides.Where(g => g.Id == seeded.Id).Select(g => g.WorkspaceId).SingleAsync(TestContext.Current.CancellationToken));

        var page = await Ed.OpenAsync($"/guides/{seeded.Id}/edit");

        var template = page.QuerySelector("template#step-template")!.InnerHtml;
        template.Should().Contain("data-action=\"extension-capture\"").And.Contain("step-extension-capture");
        var dialog = page.QuerySelector("#extension-capture-dialog")!;
        dialog.GetAttribute("data-workspace").Should().Be(workspaceId.ToString(), "the extension captures with the rules of the guide's workspace");
        dialog.QuerySelector("#extension-missing ol")!.Children.Should().HaveCount(3);
        dialog.QuerySelector("#extension-missing")!.TextContent.Should().Contain("https://nabu.test", "the steps name the server to sign in to, by its public address");
        dialog.QuerySelector("#extension-signed-out")!.HasAttribute("hidden").Should().BeTrue();
    }

    [Fact]
    public async Task Text_in_the_editor_data_cannot_close_its_script_element()
    {
        // SEC-14: the editor embeds the guide as JSON in a script element; < and > are escaped, so a title cannot end it.
        const string Title = "</script><script>alert(1)</script>";
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, Title);

        var html = await (await Ed.GetAsync($"/guides/{seeded.Id}/edit")).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        html.Should().NotContain("<script>alert(1)").And.Contain("\u003C/script\u003E");
        var page = await Ed.OpenAsync($"/guides/{seeded.Id}/edit");
        System.Text.Json.JsonDocument.Parse(page.QuerySelector("script#editor-data")!.TextContent).RootElement.GetProperty("title").GetString().Should().Be(Title);
    }

    [Fact]
    public async Task Saving_the_guide_answers_with_the_fields_as_stored()
    {
        var seeded = await app.Factory.CreateGuideAsync(GuideFixture.Ed, "Fields");
        var guide = await GetGuideAsync(seeded.Id);

        var response = await Ed.SendJsonAsync(HttpMethod.Patch, $"/api/v1/guides/{seeded.Id}", new
        {
            rowVersion = guide.RowVersion,
            title = "  Spaced    out  ",
            descriptionHtml = "<p>Hello<script>x</script></p>",
            status = "Published",
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await response.Content.ReadFromJsonAsync<GuideSavedDto>(TestContext.Current.CancellationToken);
        saved.Should().BeEquivalentTo(new { Title = "Spaced out", DescriptionHtml = "<p>Hello</p>", Status = "Published" });
    }

    private async Task<GuideDto> GetGuideAsync(Guid id)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides/{id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<GuideDto>(TestContext.Current.CancellationToken))!;
    }

    private Task<StepChangeDto> PatchStepAsync(Guid guideId, Guid stepId, object body) =>
        SendAsync(HttpMethod.Patch, $"/api/v1/guides/{guideId}/steps/{stepId}", body, HttpStatusCode.OK);

    /// <summary>Sends a successful step command as Ed and reads the answer.</summary>
    private async Task<StepChangeDto> SendAsync(HttpMethod method, string url, object? body, HttpStatusCode expected)
    {
        var response = await Ed.SendJsonAsync(method, url, body);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(expected, text);
        return System.Text.Json.JsonSerializer.Deserialize<StepChangeDto>(text, System.Text.Json.JsonSerializerOptions.Web)!;
    }

    private async Task<HttpResponseMessage> UploadAsync(Guid guideId, Guid stepId, string rowVersion, byte[] image, string contentType)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(image);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "image", "pasted.png");
        form.Add(new StringContent(rowVersion), "rowVersion");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/guides/{guideId}/steps/{stepId}/image", UriKind.Relative)) { Content = form };
        request.Headers.Add("RequestVerificationToken", await Ed.AntiforgeryTokenAsync());
        return await Ed.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>EDT-06: undoes a replaced or removed screenshot with the token the server answered with.</summary>
    private async Task<System.Text.Json.JsonElement> RestoreAsync(string url, string token, string rowVersion, HttpStatusCode expected)
    {
        var response = await Ed.SendJsonAsync(HttpMethod.Post, url, new { token, rowVersion });
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(expected, body);
        if (expected == HttpStatusCode.BadRequest)
        {
            body.Should().Contain("That screenshot can no longer be brought back.");
        }

        return expected == HttpStatusCode.OK ? System.Text.Json.JsonDocument.Parse(body).RootElement.Clone() : default;
    }

    private static string RowVersionOf(System.Text.Json.JsonElement answer) => answer.GetProperty("step").GetProperty("rowVersion").GetString()!;

    private Task<Step> StoredStepAsync(Guid stepId) =>
        GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().SingleAsync(s => s.Id == stepId, TestContext.Current.CancellationToken));

    private async Task<byte[]> ReadBlobAsync(string key)
    {
        await using var stream = await app.Factory.Services.GetRequiredService<IBlobStore>().OpenReadAsync(key, TestContext.Current.CancellationToken);
        stream.Should().NotBeNull();
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy, TestContext.Current.CancellationToken);
        return copy.ToArray();
    }

    private Task<bool> BlobExistsAsync(string key) => app.Factory.Services.GetRequiredService<IBlobStore>().ExistsAsync(key, TestContext.Current.CancellationToken);

    private async Task WaitUntilSearchFindsAsync(string word, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (true)
        {
            var response = await Ed.SendJsonAsync(HttpMethod.Get, $"/api/v1/guides?q={word}");
            var list = await response.Content.ReadFromJsonAsync<GuideListDto>(TestContext.Current.CancellationToken);
            if (list!.Total == count)
            {
                return;
            }

            DateTime.UtcNow.Should().BeBefore(deadline, $"the full-text index should find '{word}' in {count} guide(s)");
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.SteelBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}

public sealed record StepPositionDto(Guid Id, int Number, string RowVersion);

public sealed record StepChangeDto(StepDto? Step, string GuideRowVersion, IReadOnlyList<StepPositionDto> Steps);

public sealed record GuideSavedDto(string RowVersion, DateTime UpdatedUtc, string Title, string DescriptionHtml, string Status);
