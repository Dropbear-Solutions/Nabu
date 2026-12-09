using Microsoft.Playwright;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>Checks on the pictures a page shows.</summary>
public static class Images
{
    /// <summary>
    /// GEN-07 (ADR 0074): waits until <paramref name="image"/> has loaded a picture and the full image it shows (its
    /// <c>src</c>) is <paramref name="width"/> pixels wide. With <c>srcset</c> and <c>sizes</c>, <c>naturalWidth</c> is
    /// the width the picture is laid out at, not its pixels, so it cannot tell one screenshot from another.
    /// </summary>
    public static async Task ExpectWidthAsync(ILocator image, int width, int timeoutMs = 5000)
    {
        ArgumentNullException.ThrowIfNull(image);
        var measured = 0;
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        do
        {
            measured = await image.EvaluateAsync<int>("""
                async img => {
                  if (!img.complete || img.naturalWidth === 0 || !img.getAttribute('src')) return 0;
                  const picture = await createImageBitmap(await (await fetch(img.src)).blob());
                  return picture.width;
                }
                """);
            if (measured == width)
            {
                return;
            }

            await Task.Delay(100);
        }
        while (DateTime.UtcNow < deadline);

        throw new InvalidOperationException($"The image shows a picture {measured} pixels wide, not {width}.");
    }
}
