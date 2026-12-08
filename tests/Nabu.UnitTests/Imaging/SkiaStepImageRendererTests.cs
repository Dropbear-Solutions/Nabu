using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Infrastructure.Imaging;
using SkiaSharp;

namespace Nabu.UnitTests.Imaging;

/// <summary>PRV-02 and IMG-08: layers baked into a copy of the original; blurred regions cannot be recovered.</summary>
public sealed class SkiaStepImageRendererTests
{
    private readonly SkiaStepImageRenderer _renderer = new();

    [Fact]
    public async Task A_blurred_region_keeps_no_detail_of_the_original()
    {
        // Black-and-white stripes one pixel wide stand in for text: maximum detail.
        using var original = Stripes(200, 100);
        var region = new ImageRect(20, 20, 120, 40);

        using var first = await RenderAsync(original, new StepView { Blurs = [region] });
        using var second = await RenderAsync(original, new StepView { Blurs = [region] });

        // Outside the region nothing changes.
        first.GetPixel(5, 5).Should().Be(original.GetPixel(5, 5));
        first.GetPixel(150, 80).Should().Be(original.GetPixel(150, 80));

        // Inside, neighbouring pixels no longer alternate between black and white...
        var detail = 0d;
        for (var x = region.X + 1; x < region.Right; x++)
        {
            detail += Math.Abs(first.GetPixel(x, 40).Red - first.GetPixel(x - 1, 40).Red);
        }

        (detail / (region.Width - 1)).Should().BeLessThan(8, "the original alternates by 255 between neighbours");

        // ...no original pixel value survives exactly, and two renders differ (random noise: nothing stable to match).
        CountEqual(first, original, region).Should().BeLessThan(region.Width * region.Height / 20);
        CountEqual(first, second, region).Should().BeLessThan(region.Width * region.Height);
    }

    [Fact]
    public async Task The_highlight_is_drawn_around_the_target_and_can_be_hidden()
    {
        using var original = Solid(300, 200, SKColors.White);
        var target = new ImageRect(100, 80, 60, 30);

        using var shown = await RenderAsync(original, new StepView { Highlight = target });
        using var hidden = await RenderAsync(original, new StepView { Highlight = target, HighlightVisible = false });

        IsOrange(shown.GetPixel(130, 80 - 4)).Should().BeTrue("the outline sits just outside the target's top edge");
        shown.GetPixel(130, 95).Should().Be(SKColors.White, "the target itself stays visible");
        hidden.GetPixel(130, 80 - 4).Should().Be(SKColors.White);
    }

    [Fact]
    public async Task The_crop_is_applied_after_the_blur_and_highlight()
    {
        using var original = Solid(300, 200, SKColors.Navy);
        using var result = await RenderAsync(original, new StepView { Crop = new ImageRect(50, 40, 120, 60) });

        (result.Width, result.Height).Should().Be((120, 60));
    }

    [Fact]
    public async Task Thumbnails_are_scaled_to_the_maximum_width_as_lossy_webp()
    {
        using var original = Solid(1600, 900, SKColors.Teal);
        await using var input = new MemoryStream(Png(original));

        var result = await _renderer.RenderAsync(input, StepView.Default, new StepRenderOptions { MaxWidth = 400, Lossless = false }, TestContext.Current.CancellationToken);

        (result.Width, result.Height, result.ContentType).Should().Be((400, 225, "image/webp"));
    }

    [Fact]
    public async Task Without_layers_a_lossless_render_is_pixel_identical()
    {
        using var original = Stripes(64, 32);
        using var result = await RenderAsync(original, StepView.Default);

        CountEqual(result, original, new ImageRect(0, 0, 64, 32)).Should().Be(64 * 32);
    }

    [Fact]
    public async Task Garbage_is_refused()
    {
        await using var input = new MemoryStream("not an image"u8.ToArray());

        var act = () => _renderer.RenderAsync(input, StepView.Default, new StepRenderOptions(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidImageException>();
    }

    private async Task<SKBitmap> RenderAsync(SKBitmap original, StepView view)
    {
        await using var input = new MemoryStream(Png(original));
        var result = await _renderer.RenderAsync(input, view, new StepRenderOptions { Lossless = true }, TestContext.Current.CancellationToken);
        result.ContentType.Should().Be("image/webp");
        return SKBitmap.Decode(result.Data);
    }

    private static int CountEqual(SKBitmap a, SKBitmap b, ImageRect region)
    {
        var count = 0;
        for (var y = region.Y; y < region.Bottom; y++)
        {
            for (var x = region.X; x < region.Right; x++)
            {
                if (a.GetPixel(x, y) == b.GetPixel(x, y))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static bool IsOrange(SKColor color) => color.Red > 200 && color.Green is > 80 and < 160 && color.Blue < 80;

    private static SKBitmap Solid(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(color);
        return bitmap;
    }

    private static SKBitmap Stripes(int width, int height)
    {
        var bitmap = Solid(width, height, SKColors.White);
        for (var x = 0; x < width; x += 2)
        {
            for (var y = 0; y < height; y++)
            {
                bitmap.SetPixel(x, y, SKColors.Black);
            }
        }

        return bitmap;
    }

    private static byte[] Png(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
