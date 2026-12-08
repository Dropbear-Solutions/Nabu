using System.Buffers.Binary;
using Nabu.Core.Imaging;
using Nabu.Infrastructure.Imaging;
using SkiaSharp;

namespace Nabu.UnitTests.Imaging;

/// <summary>Upload validation: only PNG, JPEG and WebP; size checked before decoding; everything re-encoded.</summary>
public sealed class SkiaImageProcessorTests
{
    private readonly SkiaImageProcessor _processor = new();

    [Fact]
    public async Task Images_are_scaled_to_fit_and_re_encoded_as_webp()
    {
        var result = await ProcessAsync(Encode(Solid(1000, 500, SKColors.Teal), SKEncodedImageFormat.Png), new ImageProcessingOptions { MaxWidth = 400, MaxHeight = 400 });

        (result.Width, result.Height, result.Extension, result.ContentType).Should().Be((400, 200, "webp", "image/webp"));
        result.Data.AsSpan(0, 4).SequenceEqual("RIFF"u8).Should().BeTrue();
    }

    [Fact]
    public async Task Small_images_are_not_enlarged_and_square_crop_takes_the_centre()
    {
        var bitmap = Solid(300, 100, SKColors.Red);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint { Color = SKColors.Lime };
            canvas.DrawRect(100, 0, 100, 100, paint);
        }

        var result = await ProcessAsync(Encode(bitmap, SKEncodedImageFormat.Png), new ImageProcessingOptions { MaxWidth = 256, MaxHeight = 256, SquareCrop = true, Format = ImageOutputFormat.Png });

        (result.Width, result.Height).Should().Be((100, 100));
        using var decoded = SKBitmap.Decode(result.Data);
        decoded.GetPixel(50, 50).Should().Be(SKColors.Lime);
    }

    [Fact]
    public async Task Lossless_webp_at_full_size_keeps_every_pixel()
    {
        var bitmap = Solid(64, 32, SKColors.White);
        for (var x = 0; x < 64; x += 2)
        {
            for (var y = 0; y < 32; y++)
            {
                bitmap.SetPixel(x, y, SKColors.Black);
            }
        }

        var expected = bitmap.Pixels; // Encode disposes the bitmap.
        var result = await ProcessAsync(Encode(bitmap, SKEncodedImageFormat.Png), new ImageProcessingOptions { Lossless = true });

        using var decoded = SKBitmap.Decode(result.Data);
        decoded.Pixels.Should().Equal(expected, "screenshot text must stay sharp");
    }

    [Theory]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' onload='alert(1)'/>")]
    [InlineData("GIF89a....")]
    [InlineData("%PDF-1.7")]
    [InlineData("")]
    public async Task Anything_but_png_jpeg_or_webp_is_refused(string content)
    {
        var act = () => ProcessAsync(System.Text.Encoding.ASCII.GetBytes(content), new ImageProcessingOptions());

        (await act.Should().ThrowAsync<InvalidImageException>()).Which.Message.Should().Be("Upload a PNG, JPEG or WebP image.");
    }

    [Fact]
    public async Task Files_over_the_byte_limit_are_refused_while_reading()
    {
        var png = Encode(Solid(200, 200, SKColors.Black), SKEncodedImageFormat.Png);

        var act = () => ProcessAsync(png, new ImageProcessingOptions { MaxInputBytes = png.Length - 1 });

        await act.Should().ThrowAsync<InvalidImageException>();
    }

    [Fact]
    public async Task Images_declaring_too_many_pixels_are_refused_before_decoding()
    {
        var bomb = PngHeader(30_000, 30_000);

        var act = () => ProcessAsync(bomb, new ImageProcessingOptions());

        (await act.Should().ThrowAsync<InvalidImageException>()).Which.Message.Should().BeOneOf("The image is too large.", "The image could not be read.");
    }

    [Fact]
    public async Task Trailing_payloads_and_metadata_never_survive()
    {
        var polyglot = Encode(Solid(50, 50, SKColors.White), SKEncodedImageFormat.Png).Concat("<?php system($_GET['c']); ?>"u8.ToArray()).ToArray();

        var result = await ProcessAsync(polyglot, new ImageProcessingOptions { Format = ImageOutputFormat.Png });

        System.Text.Encoding.ASCII.GetString(result.Data).Should().NotContain("<?php");
    }

    [Fact]
    public async Task Exif_orientation_is_applied_so_the_stored_image_is_upright()
    {
        // Stored 40×20: left half red, right half blue. EXIF 6 means "rotate 90° clockwise to display".
        var bitmap = Solid(40, 20, SKColors.Red);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint { Color = SKColors.Blue };
            canvas.DrawRect(20, 0, 20, 20, paint);
        }

        var jpeg = WithExifOrientation(Encode(bitmap, SKEncodedImageFormat.Jpeg), 6);
        var result = await ProcessAsync(jpeg, new ImageProcessingOptions { Format = ImageOutputFormat.Png });

        (result.Width, result.Height).Should().Be((20, 40));
        using var decoded = SKBitmap.Decode(result.Data);
        decoded.GetPixel(10, 5).Red.Should().BeGreaterThan((byte)200);
        decoded.GetPixel(10, 35).Blue.Should().BeGreaterThan((byte)200);
    }

    private Task<ProcessedImage> ProcessAsync(byte[] bytes, ImageProcessingOptions options) =>
        _processor.ProcessAsync(new MemoryStream(bytes), options, TestContext.Current.CancellationToken);

    private static SKBitmap Solid(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        return bitmap;
    }

    private static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format)
    {
        using (bitmap)
        using (var image = SKImage.FromBitmap(bitmap))
        using (var data = image.Encode(format, 100))
        {
            return data.ToArray();
        }
    }

    /// <summary>A PNG with a valid IHDR claiming huge dimensions and no real pixel data.</summary>
    private static byte[] PngHeader(int width, int height)
    {
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        using var stream = new MemoryStream();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(stream, "IHDR"u8, ihdr);
        WriteChunk(stream, "IDAT"u8, [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        WriteChunk(stream, "IEND"u8, []);
        return stream.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        var crcInput = new byte[type.Length + data.Length];
        type.CopyTo(crcInput);
        data.CopyTo(crcInput.AsSpan(type.Length));
        stream.Write(crcInput);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(crcInput));
        stream.Write(crc);
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    /// <summary>Inserts a minimal EXIF APP1 segment (big-endian TIFF, one Orientation entry) after the JPEG SOI marker.</summary>
    private static byte[] WithExifOrientation(byte[] jpeg, ushort orientation)
    {
        byte[] app1 =
        [
            0xFF, 0xE1, 0x00, 0x22,
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08,
            0x00, 0x01,
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, (byte)(orientation >> 8), (byte)orientation, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
        ];
        return [.. jpeg.AsSpan(0, 2), .. app1, .. jpeg.AsSpan(2)];
    }
}
