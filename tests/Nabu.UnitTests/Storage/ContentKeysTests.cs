using System.Security.Cryptography;
using Nabu.Core.Guides;
using Nabu.Core.Imaging;
using Nabu.Core.Storage;

namespace Nabu.UnitTests.Storage;

/// <summary>ADR 0027 and 0028: content addresses, the image source hash and the rendition sizes.</summary>
public sealed class ContentKeysTests
{
    [Fact]
    public void A_content_key_is_the_sha256_of_the_bytes_and_a_valid_key()
    {
        byte[] data = [1, 2, 3, 4];

        var key = BlobKeys.ForContent(data, ".webp");

        key.Should().Be($"sha256/{Convert.ToHexStringLower(SHA256.HashData(data))}.webp");
        BlobKeys.IsValid(key).Should().BeTrue();
        BlobKeys.IsContent(key).Should().BeTrue();
        BlobKeys.ForContent(data, "webp").Should().Be(key, "the same bytes always have the same address");
        BlobKeys.ForContent([1, 2, 3, 5], "webp").Should().NotBe(key);
    }

    [Theory]
    [InlineData("guides/0123456789abcdef0123456789abcdef/a.webp")]
    [InlineData("renditions/0123456789abcdef0123456789abcdef.webp")]
    [InlineData("sha256")]
    [InlineData("sha256/../logos/x.webp")]
    [InlineData(null)]
    public void Other_keys_are_not_content_keys(string? key) => BlobKeys.IsContent(key).Should().BeFalse();

    [Fact]
    public void The_image_source_hash_changes_with_the_image_and_the_layers_only()
    {
        var baseline = ImageSource.Hash("sha256/aa.webp", "{}");

        ImageSource.Hash("sha256/aa.webp", "{}").Should().Equal(baseline, "copies of a step share their renditions");
        ImageSource.Hash("sha256/bb.webp", "{}").Should().NotEqual(baseline);
        ImageSource.Hash("sha256/aa.webp", "{\"blurs\":[]}").Should().NotEqual(baseline);
        ImageSource.Hash("sha256/aa.webp", null).Should().Equal(ImageSource.Hash("sha256/aa.webp", string.Empty), "the database treats a missing view as empty");

        // The same function as the computed column: SHA-256 of the UTF-16 text "{key}\n{view}".
        baseline.Should().Equal(SHA256.HashData(System.Text.Encoding.Unicode.GetBytes("sha256/aa.webp\n{}")));
    }

    [Theory]
    [InlineData(300, new[] { 0 })]
    [InlineData(400, new[] { 0 })]
    [InlineData(401, new[] { 400, 0 })]
    [InlineData(1280, new[] { 400, 800, 0 })]
    [InlineData(2560, new[] { 400, 800, 1280, 1920, 0 })]
    public void Only_sizes_smaller_than_the_image_are_made(int width, int[] sizes) =>
        RenditionSizes.For(width).Should().Equal(sizes);

    [Theory]
    [InlineData(400, 1280, 400)]
    [InlineData(800, 640, 0)]
    [InlineData(0, 1280, 0)]
    [InlineData(500, 1280, 0)]
    public void A_size_the_image_does_not_exceed_is_served_by_the_full_image(int size, int width, int expected) =>
        RenditionSizes.Effective(size, width).Should().Be(expected);

    [Theory]
    [InlineData(400, 1280, -400)]
    [InlineData(800, 640, -1)]
    [InlineData(1920, 2560, -1920)]
    [InlineData(500, 1280, -1)]
    [InlineData(0, 1280, -1)]
    public void GEN_07_the_editors_image_has_smaller_copies_for_the_step_cards_ADR_0074(int width, int imageWidth, int expected)
    {
        var size = RenditionSizes.EditorAt(width);
        RenditionSizes.IsEditor(size).Should().BeTrue("a copy of the editors' image is still the editors' image: every blur drawn in, no crop");
        RenditionSizes.Effective(size, imageWidth).Should().Be(expected);
        RenditionSizes.IsEditor(RenditionSizes.Full).Should().BeFalse();
        RenditionSizes.IsEditor(RenditionSizes.Thumbnail).Should().BeFalse();
        var options = RenditionSizes.Options(RenditionSizes.EditorAt(800));
        (options.MaxWidth, options.Lossless).Should().Be((800, false));
        RenditionSizes.Options(RenditionSizes.Editor).Lossless.Should().BeTrue("the image editor draws over exact pixels");
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(1, 400)]
    [InlineData(400, 400)]
    [InlineData(401, 800)]
    [InlineData(1920, 1920)]
    [InlineData(5000, 0)]
    public void A_requested_width_picks_the_nearest_size_not_smaller(int? requested, int expected) =>
        RenditionSizes.Parse(requested).Should().Be(expected);
}
