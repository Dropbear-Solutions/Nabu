using Nabu.Core.Storage;

namespace Nabu.UnitTests.Storage;

public sealed class BlobKeysTests
{
    [Theory]
    [InlineData("images/abc/def.webp")]
    [InlineData("exports/0f0e/report.pdf")]
    [InlineData("health/x.bin")]
    public void Accepts_well_formed_keys(string key) => BlobKeys.IsValid(key).Should().BeTrue();

    [Theory]
    [InlineData("")]
    [InlineData("../etc/passwd")]
    [InlineData("images/../../secret")]
    [InlineData("/absolute/path.png")]
    [InlineData("images\\windows.png")]
    [InlineData("Images/Upper.png")]
    [InlineData("images//double.png")]
    [InlineData("images/%2e%2e/x")]
    public void Rejects_keys_that_could_escape_the_store(string key) => BlobKeys.IsValid(key).Should().BeFalse();

    [Fact]
    public void New_keys_are_valid_and_unique()
    {
        var scope = Guid.NewGuid();
        var a = BlobKeys.New("images", scope, "webp");
        var b = BlobKeys.New("images", scope, ".webp");
        BlobKeys.IsValid(a).Should().BeTrue();
        a.Should().NotBe(b);
        a.Should().StartWith($"images/{scope:N}/").And.EndWith(".webp");
    }

    [Theory]
    [InlineData("a/b.webp", "image/webp")]
    [InlineData("a/b.PNG", "image/png")]
    [InlineData("a/b.zip", "application/zip")]
    [InlineData("a/b.unknown", "application/octet-stream")]
    public void Maps_extensions_to_content_types(string key, string expected) =>
        BlobKeys.GetContentType(key).Should().Be(expected);
}
