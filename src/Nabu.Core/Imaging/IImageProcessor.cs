namespace Nabu.Core.Imaging;

/// <summary>Output encoding for a processed image.</summary>
public enum ImageOutputFormat
{
    WebP,
    Png,
}

/// <summary>How an uploaded image is validated and re-encoded.</summary>
public sealed record ImageProcessingOptions
{
    public int MaxWidth { get; init; } = 4096;

    public int MaxHeight { get; init; } = 4096;

    /// <summary>Crop to the centred square before resizing (avatars).</summary>
    public bool SquareCrop { get; init; }

    public ImageOutputFormat Format { get; init; } = ImageOutputFormat.WebP;

    public int Quality { get; init; } = 85;

    /// <summary>Encode WebP losslessly (screenshots: sharp text, and blur regions stay exact for the renderer).</summary>
    public bool Lossless { get; init; }

    public long MaxInputBytes { get; init; } = 10 * 1024 * 1024;

    /// <summary>Decompression-bomb guard: images with more pixels than this are refused before decoding.</summary>
    public long MaxInputPixels { get; init; } = 60_000_000;
}

/// <summary>A decoded and re-encoded image (metadata stripped).</summary>
public sealed record ProcessedImage(byte[] Data, int Width, int Height, string Extension, string ContentType);

/// <summary>Raised when an upload is not an acceptable image; the message is safe to show to the user.</summary>
public sealed class InvalidImageException : Exception
{
    public InvalidImageException()
    {
    }

    public InvalidImageException(string message)
        : base(message)
    {
    }

    public InvalidImageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Validates uploads (PNG, JPEG or WebP only), decodes them and re-encodes them on the server.</summary>
public interface IImageProcessor
{
    /// <exception cref="InvalidImageException">The input is not a supported, sane image.</exception>
    Task<ProcessedImage> ProcessAsync(Stream input, ImageProcessingOptions options, CancellationToken cancellationToken);
}
