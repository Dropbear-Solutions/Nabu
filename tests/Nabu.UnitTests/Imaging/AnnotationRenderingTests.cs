using System.Runtime.CompilerServices;
using Nabu.Core.Guides;
using Nabu.Infrastructure.Imaging;
using SkiaSharp;

namespace Nabu.UnitTests.Imaging;

/// <summary>
/// IMG-04 to IMG-07 and A11Y-04 (ADR 0055): annotations are drawn as <see cref="AnnotationStyle"/> says, pinned by a
/// golden image (set <c>NABU_UPDATE_GOLDEN=1</c> to write it again after a deliberate change, and look at the result),
/// and the view keeps only annotations that can be drawn.
/// </summary>
public sealed class AnnotationRenderingTests
{
    private const int Width = 640;
    private const int Height = 400;
    private static readonly SKColor Paper = new(0xF3, 0xF4, 0xF6);
    private readonly SkiaStepImageRenderer _renderer = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every kind of annotation at once, over a background with lines to show what spotlights dim.</summary>
    private static StepView Everything => new()
    {
        Annotations =
        [
            new(Guid.Parse("00000000-0000-0000-0000-000000000001"), AnnotationKind.Spotlight, Box: new ImageRect(360, 220, 220, 140)),
            new(Guid.Parse("00000000-0000-0000-0000-000000000002"), AnnotationKind.Rectangle, Box: new ImageRect(40, 40, 160, 90), Color: "#DC2626"),
            new(Guid.Parse("00000000-0000-0000-0000-000000000003"), AnnotationKind.Ellipse, Box: new ImageRect(230, 40, 120, 90), Color: "#2563EB", Size: AnnotationSize.Large),
            new(Guid.Parse("00000000-0000-0000-0000-000000000004"), AnnotationKind.Line, Points: [new(40, 170), new(200, 200)], Color: "#16A34A", Size: AnnotationSize.Small),
            new(Guid.Parse("00000000-0000-0000-0000-000000000005"), AnnotationKind.Arrow, Points: [new(60, 330), new(300, 240)]),
            new(Guid.Parse("00000000-0000-0000-0000-000000000006"), AnnotationKind.Arrow, Points: [new(560, 60), new(420, 150)], Color: "#FFD60A", HighContrast: true),
            new(Guid.Parse("00000000-0000-0000-0000-000000000007"), AnnotationKind.Freehand, Points: [new(400, 60), new(420, 80), new(450, 70), new(470, 100), new(500, 90)], Color: "#9333EA"),
            new(Guid.Parse("00000000-0000-0000-0000-000000000008"), AnnotationKind.Text, Box: new ImageRect(380, 240, 10, 10), Text: "Choose a plan\nthen Save"),
            new(Guid.Parse("00000000-0000-0000-0000-000000000009"), AnnotationKind.Badge, Points: [new(40, 40)], Number: 1, Color: "#111827"),
            new(Guid.Parse("00000000-0000-0000-0000-00000000000a"), AnnotationKind.Badge, Points: [new(600, 360)], Number: 12, Size: AnnotationSize.Large),
        ],
    };

    [Fact]
    public async Task Every_kind_of_annotation_is_drawn_as_the_golden_image_shows()
    {
        using var rendered = await RenderAsync(Background(), Everything);
        var golden = GoldenPath("annotations.png");
        if (Environment.GetEnvironmentVariable("NABU_UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(golden)!);
            using var image = SKImage.FromBitmap(rendered);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(golden, png.ToArray(), Ct);
        }

        File.Exists(golden).Should().BeTrue("the golden image is committed; NABU_UPDATE_GOLDEN=1 writes it");
        using var expected = SKBitmap.Decode(golden);
        (expected.Width, expected.Height).Should().Be((Width, Height));

        // Anti-aliasing and font hinting may differ by a few levels between machines; shapes may not.
        var different = 0;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var a = rendered.GetPixel(x, y);
                var b = expected.GetPixel(x, y);
                if (Math.Abs(a.Red - b.Red) > 24 || Math.Abs(a.Green - b.Green) > 24 || Math.Abs(a.Blue - b.Blue) > 24)
                {
                    different++;
                }
            }
        }

        different.Should().BeLessThan(Width * Height / 200, "at most half a percent of the pixels may differ from the golden image");
    }

    [Fact]
    public async Task A_spotlight_dims_everything_but_its_area()
    {
        var view = new StepView { Annotations = [new(Guid.NewGuid(), AnnotationKind.Spotlight, Box: new ImageRect(100, 100, 200, 100))] };
        using var rendered = await RenderAsync(Solid(Paper), view);

        rendered.GetPixel(200, 150).Should().Be(Paper, "inside the spotlight nothing changes");
        var outside = rendered.GetPixel(20, 20);
        outside.Red.Should().BeLessThan((byte)(Paper.Red * 0.5), "outside, the screenshot is darkened");
    }

    [Fact]
    public async Task A_badge_shows_its_number_in_a_circle_of_its_colour_with_readable_text()
    {
        var view = new StepView { Annotations = [new(Guid.NewGuid(), AnnotationKind.Badge, Points: [new(200, 150)], Number: 7, Color: "#2563EB", Size: AnnotationSize.Large)] };
        using var rendered = await RenderAsync(Solid(Paper), view);
        var radius = AnnotationStyle.Unit(Width, Height) * AnnotationStyle.BadgeScale[AnnotationSize.Large] / 2;

        IsNear(rendered.GetPixel(200 - (int)(radius * 0.8), 150), SKColor.Parse("#2563EB")).Should().BeTrue("the circle is filled with the badge's colour");
        rendered.GetPixel(200 + (int)(radius + 3), 150).Should().Be(Paper, "nothing is drawn outside the circle");
        CountNear(rendered, new ImageRect(200 - 10, 150 - 10, 20, 20), SKColors.White).Should().BePositive("the number is white on a dark colour");
    }

    [Fact]
    public async Task High_contrast_annotations_have_a_contrasting_outline()
    {
        var plain = new StepView { Annotations = [new(Guid.NewGuid(), AnnotationKind.Line, Points: [new(50, 200), new(590, 200)], Color: "#111827")] };
        var contrast = new StepView { Annotations = [new(Guid.NewGuid(), AnnotationKind.Line, Points: [new(50, 200), new(590, 200)], Color: "#111827", HighContrast: true)] };
        using var background = Solid(SKColors.Black);
        using var withoutOutline = await RenderAsync(background, plain);
        using var withOutline = await RenderAsync(background, contrast);
        var stroke = AnnotationStyle.Unit(Width, Height);

        // Just beyond the stroke, the high-contrast line has a white edge; the plain one leaves the black page.
        var edge = 200 + (int)Math.Ceiling(stroke / 2);
        withoutOutline.GetPixel(320, edge).Should().Be(SKColors.Black);
        withOutline.GetPixel(320, edge).Red.Should().BeGreaterThan(200);
    }

    [Fact]
    public void The_view_keeps_only_annotations_that_can_be_drawn_and_cleans_their_fields()
    {
        var id = Guid.NewGuid();
        var view = new StepView
        {
            Annotations =
            [
                new(id, AnnotationKind.Rectangle, Box: new ImageRect(-20, -20, 100, 100), Points: [new(1, 1)], Text: "dropped", Color: "#abcdef"),
                new(Guid.NewGuid(), AnnotationKind.Arrow, Points: [new(10, 10), new(10, 10)]),
                new(Guid.NewGuid(), AnnotationKind.Text, Box: new ImageRect(5, 5, 1, 1), Text: " \n\t "),
                new(Guid.NewGuid(), AnnotationKind.Badge, Points: [new(5, 5)], Number: 0),
                new(Guid.NewGuid(), AnnotationKind.Line, Points: [new(0, 0), new(5000, 5000)], Color: "orange"),
                new(Guid.NewGuid(), AnnotationKind.Text, Box: new ImageRect(5, 5, 1, 1), Text: "one\u0007\r\ntwo\nthree\nfour\nfive\nsix " + new string('x', 300)),
                new(id, AnnotationKind.Ellipse, Box: new ImageRect(1, 1, 5, 5)),
            ],
        }.Normalize(Width, Height);

        view.Annotations.Should().HaveCount(3, "an arrow of one point, empty text, badge 0 and a second annotation with the same id are dropped");
        var rectangle = view.Annotations[0];
        (rectangle.Box, rectangle.Points, rectangle.Text, rectangle.Color).Should().Be((new ImageRect(0, 0, 80, 80), (IReadOnlyList<ImagePoint>?)null, (string?)null, "#ABCDEF"));
        view.Annotations[1].Points.Should().Equal(new ImagePoint(0, 0), new ImagePoint(Width - 1, Height - 1));
        view.Annotations[1].Color.Should().Be(AnnotationStyle.DefaultColor, "a colour that is not #RRGGBB is the default");
        view.Annotations[2].Text.Should().Be("one\ntwo\nthree\nfour\nfive", "control characters become spaces, lines are trimmed and only five are kept");
        new StepView { Annotations = view.Annotations }.ToEditorBase().Annotations.Should().BeEmpty("the editor draws annotations itself");
        StepView.TryParse(new StepView { Annotations = view.Annotations }.ToJson(), out var parsed).Should().BeTrue();
        parsed.Annotations.Should().BeEquivalentTo(view.Annotations);
        new StepView { Annotations = view.Annotations }.ToJson().Should().Contain("\"kind\":\"Rectangle\"", "kinds are stored by name");
    }

    [Theory]
    [InlineData("#FFD60A", "#111827")]
    [InlineData("#F97316", "#111827")]
    [InlineData("#2563EB", "#FFFFFF")]
    [InlineData("#111827", "#FFFFFF")]
    public void Text_on_a_colour_is_dark_on_light_colours_and_white_on_dark_ones(string color, string expected) =>
        AnnotationStyle.TextOn(color).Should().Be(expected);

    private async Task<SKBitmap> RenderAsync(SKBitmap original, StepView view)
    {
        using var image = SKImage.FromBitmap(original);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        await using var input = new MemoryStream(png.ToArray());
        var result = await _renderer.RenderAsync(input, view, new Nabu.Core.Imaging.StepRenderOptions { Lossless = true }, Ct);
        return SKBitmap.Decode(result.Data);
    }

    /// <summary>A light page with a grid, like a screenshot with some structure.</summary>
    private static SKBitmap Background()
    {
        var bitmap = Solid(Paper);
        using var canvas = new SKCanvas(bitmap);
        using var line = new SKPaint { Color = new SKColor(0xD1, 0xD5, 0xDB), StrokeWidth = 1 };
        for (var x = 0; x < Width; x += 40)
        {
            canvas.DrawLine(x, 0, x, Height, line);
        }

        for (var y = 0; y < Height; y += 40)
        {
            canvas.DrawLine(0, y, Width, y, line);
        }

        return bitmap;
    }

    private static SKBitmap Solid(SKColor color)
    {
        var bitmap = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(color);
        return bitmap;
    }

    private static bool IsNear(SKColor a, SKColor b) =>
        Math.Abs(a.Red - b.Red) <= 8 && Math.Abs(a.Green - b.Green) <= 8 && Math.Abs(a.Blue - b.Blue) <= 8;

    private static int CountNear(SKBitmap bitmap, ImageRect region, SKColor color)
    {
        var count = 0;
        for (var y = region.Y; y < region.Bottom; y++)
        {
            for (var x = region.X; x < region.Right; x++)
            {
                count += IsNear(bitmap.GetPixel(x, y), color) ? 1 : 0;
            }
        }

        return count;
    }

    private static string GoldenPath(string name, [CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "Golden", name);
}
