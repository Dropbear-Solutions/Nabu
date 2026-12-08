using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Storage;

namespace Nabu.UnitTests.Configuration;

public sealed class OptionsValidationTests
{
    [Theory]
    [InlineData("https://nabu.example.com", true)]
    [InlineData("https://nabu.example.com/sub/", true)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("http://127.0.0.1:5000", true)]
    [InlineData("http://nabu.example.com", false)]
    [InlineData("http://192.168.1.20:8080", false)]
    [InlineData("nabu.example.com", false)]
    [InlineData("ftp://nabu.example.com", false)]
    [InlineData("https://nabu.example.com/?x=1", false)]
    [InlineData("", false)]
    public void PublicBaseUrl_must_be_an_absolute_https_url_or_localhost(string value, bool valid) =>
        IsValid(new PublicUrlOptions { PublicBaseUrl = value }).Should().Be(valid);

    [Fact]
    public void Absolute_urls_come_from_PublicBaseUrl()
    {
        var urls = new PublicUrls(Options.Create(new PublicUrlOptions { PublicBaseUrl = "https://nabu.example.com/sub" }));
        urls.Absolute("/s/abc").Should().Be(new Uri("https://nabu.example.com/sub/s/abc"));
        urls.Absolute("guides/1").Should().Be(new Uri("https://nabu.example.com/sub/guides/1"));
    }

    [Fact]
    public void Absolute_refuses_external_urls()
    {
        var urls = new PublicUrls(Options.Create(new PublicUrlOptions { PublicBaseUrl = "https://nabu.example.com" }));
        var act = () => urls.Absolute("https://evil.example/");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Encryption_enabled_without_a_valid_key_fails_validation()
    {
        IsValid(new StorageOptions { Encryption = { Enabled = true } }).Should().BeFalse();
        IsValid(new StorageOptions { Encryption = { Enabled = true, Key = Convert.ToBase64String(new byte[16]) } }).Should().BeFalse();
        IsValid(new StorageOptions { Encryption = { Enabled = true, Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) } }).Should().BeTrue();
        IsValid(new StorageOptions()).Should().BeTrue();
    }

    [Fact]
    public void Unsupported_storage_provider_fails_validation() =>
        IsValid(new StorageOptions { Provider = "S3" }).Should().BeFalse();

    private static bool IsValid(object options)
    {
        var results = new List<ValidationResult>();
        return Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);
    }
}
