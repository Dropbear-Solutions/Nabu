using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Imaging;
using SkiaSharp;

namespace Nabu.Recorder.Core.Tests;

/// <summary>DSK-03, DSK-07: a captured frame is cut to what the step shows, blurred on the computer, and kept as a PNG.</summary>
public sealed class StepImageTests
{
    [Fact]
    public void A_frame_is_cut_and_the_blurred_region_keeps_none_of_its_pixels()
    {
        const int width = 400, height = 300, pitch = (width * 4) + 64;
        var frame = Frame(width, height, pitch);

        var png = StepImage.FromBgra(frame, width, height, pitch, new PixelRect(100, 50, 200, 150), [new PixelRect(20, 20, 60, 40)]);

        using var image = SKBitmap.Decode(png);
        (image.Width, image.Height).Should().Be((200, 150));
        image.GetPixel(150, 120).Should().Be(Expected(250, 170), "outside the blur the pixels are the frame's, shifted by the cut");
        var changed = 0;
        for (var y = 20; y < 60; y++)
        {
            for (var x = 20; x < 80; x++)
            {
                if (image.GetPixel(x, y) != Expected(x + 100, y + 50))
                {
                    changed++;
                }
            }
        }

        changed.Should().BeGreaterThan(60 * 40 * 9 / 10, "the region is destroyed, not softened");
    }

    [Fact]
    public void DSK_07_a_blacked_out_region_is_black_and_the_rest_is_kept()
    {
        const int width = 400, height = 300, pitch = width * 4;
        var frame = Frame(width, height, pitch);

        var png = StepImage.FromBgra(frame, width, height, pitch, new PixelRect(100, 50, 200, 150), [], [new PixelRect(20, 20, 60, 40), new PixelRect(190, 140, 50, 50)]);

        using var image = SKBitmap.Decode(png);
        image.GetPixel(20, 20).Should().Be(SKColors.Black);
        image.GetPixel(79, 59).Should().Be(SKColors.Black);
        image.GetPixel(199, 149).Should().Be(SKColors.Black, "a region partly outside the image is cut to it");
        image.GetPixel(80, 60).Should().Be(Expected(180, 110), "outside it the pixels are the frame's");
        image.GetPixel(150, 120).Should().Be(Expected(250, 170));
    }

    [Fact]
    public void DSK_07_a_blur_around_a_blacked_out_window_blurs_black_not_the_window()
    {
        // A white "window" on black: if the blur came first, its light would spread into the blurred pixels around it.
        const int width = 200, height = 100, pitch = width * 4;
        var frame = new byte[pitch * height];
        var window = new PixelRect(60, 30, 40, 20);
        for (var y = window.Y; y < window.Bottom; y++)
        {
            frame.AsSpan((y * pitch) + (window.X * 4), window.Width * 4).Fill(255);
        }

        var blur = new PixelRect(40, 10, 80, 60);
        var png = StepImage.FromBgra(frame, width, height, pitch, new PixelRect(0, 0, width, height), [blur], [window]);

        using var image = SKBitmap.Decode(png);
        for (var y = blur.Y; y < blur.Bottom; y++)
        {
            for (var x = blur.X; x < blur.Right; x++)
            {
                var pixel = image.GetPixel(x, y);
                Math.Max(pixel.Red, Math.Max(pixel.Green, pixel.Blue)).Should().BeLessThan(40, $"({x}, {y}) is blurred from black only");
            }
        }
    }

    [Fact]
    public void Blurring_twice_gives_different_pixels_so_there_is_nothing_stable_to_match_text_against()
    {
        const int width = 120, height = 80;
        var frame = Frame(width, height, width * 4);
        var whole = new PixelRect(0, 0, width, height);

        var first = StepImage.FromBgra(frame, width, height, width * 4, whole, [whole]);
        var second = StepImage.FromBgra(frame, width, height, width * 4, whole, [whole]);

        first.Should().NotEqual(second);
    }

    [Fact]
    public void A_frame_whose_size_does_not_match_its_pixels_is_refused()
    {
        var act = () => StepImage.FromBgra(new byte[100], 400, 300, 1600, new PixelRect(0, 0, 10, 10), []);

        act.Should().Throw<ArgumentException>();
    }

    private static SKColor Expected(int x, int y) => new((byte)(y % 256), (byte)((x * 3) % 256), (byte)(x % 256), 255);

    /// <summary>A BGRA frame with padding at the end of each row, as Direct3D textures have, and alpha left at 0.</summary>
    private static byte[] Frame(int width, int height, int pitch)
    {
        var pixels = new byte[pitch * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = (y * pitch) + (x * 4);
                var color = Expected(x, y);
                pixels[offset] = color.Blue;
                pixels[offset + 1] = color.Green;
                pixels[offset + 2] = color.Red;
                pixels[offset + 3] = 0;
            }
        }

        return pixels;
    }
}
