using Microsoft.Playwright;
using SkiaSharp;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>Checks on the pictures a page shows.</summary>
public static class Images
{
    /// <summary>The test server's certificate is one the browser is told to trust; requests made outside a page are told the same.</summary>
    private static readonly APIRequestContextOptions Trusting = new() { IgnoreHTTPSErrors = true };

    /// <summary>
    /// GEN-07 (ADR 0074): waits until <paramref name="image"/> has loaded a picture and the full image it shows (its
    /// <c>src</c>) is <paramref name="width"/> pixels wide. With <c>srcset</c> and <c>sizes</c>, <c>naturalWidth</c> is
    /// the width the picture is laid out at, not its pixels, so it cannot tell one screenshot from another.
    /// </summary>
    /// <remarks>
    /// The image's address is fetched again to measure it, with the page's sign-in but outside the page, so a failed
    /// request is not one of the page's console errors. While a change is on its way the address can be out of date
    /// (a screenshot removed, or replaced since): the server answers 404 for it, which counts as not loaded yet.
    /// </remarks>
    public static async Task ExpectWidthAsync(ILocator image, int width, int timeoutMs = 5000)
    {
        ArgumentNullException.ThrowIfNull(image);
        var measured = 0;
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        do
        {
            measured = 0;
            var source = await image.EvaluateAsync<string?>("img => img.complete && img.naturalWidth > 0 && img.getAttribute('src') ? img.src : null");
            if (source is not null)
            {
                var response = await image.Page.Context.APIRequest.GetAsync(source, Trusting);
                if (response.Ok)
                {
                    measured = SKBitmap.DecodeBounds(await response.BodyAsync()).Width;
                }
            }

            if (measured == width)
            {
                return;
            }

            await Task.Delay(100);
        }
        while (DateTime.UtcNow < deadline);

        throw new InvalidOperationException($"The image shows a picture {measured} pixels wide, not {width}.");
    }

    /// <summary>
    /// The editor draws <paramref name="image"/>, a screenshot <paramref name="width"/> by <paramref name="height"/>
    /// pixels, in its own proportions, cropped or not (a crop moves and zooms it inside its frame), and not squashed into
    /// the 300 by 150 pixels a browser gives an image whose size it does not take from the picture (<c>sizes="auto"</c>).
    /// </summary>
    public static async Task ExpectProportionsAsync(ILocator image, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(image);
        var box = await image.BoundingBoxAsync() ?? throw new InvalidOperationException("The image is not shown.");
        ((double)box.Height / box.Width).Should().BeApproximately((double)height / width, 0.01, "the screenshot keeps its proportions");
    }
}
