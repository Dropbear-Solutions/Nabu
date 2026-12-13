using System.Globalization;
using System.Security.Cryptography;
using Nabu.Web.Security;

namespace Nabu.UnitTests.Security;

/// <summary>
/// NFR-09 (ADR 0087): the start-up line and "--post-quantum-check" say whether ML-KEM is available and which OpenSSL
/// is in use. CI also runs these tests in the Ubuntu 26.04 SDK image, where OpenSSL 3.5 has ML-KEM.
/// </summary>
public sealed class PostQuantumSupportTests
{
    [Theory]
    [InlineData(0x30500050L, "3.5.5")]
    [InlineData(0x300000D0L, "3.0.13")]
    [InlineData(0x30600000L, "3.6.0")]
    [InlineData(0x1010117FL, "1.1.1w")]
    [InlineData(0x1010100FL, "1.1.1")]
    public void OpenSsl_version_numbers_read_as_text(long number, string expected) =>
        PostQuantumSupport.OpenSslVersion(number).Should().Be(expected);

    [Fact]
    public void The_line_says_whether_ml_kem_is_available_and_with_what()
    {
        PostQuantumSupport.Describe(true, "OpenSSL 3.5.5").Should().Be("Post-quantum ML-KEM is available on this system (OpenSSL 3.5.5).");
        PostQuantumSupport.Describe(false, "OpenSSL 3.0.13").Should().Be("Post-quantum ML-KEM is not available on this system (OpenSSL 3.0.13).");
        PostQuantumSupport.Describe().Should().Be(PostQuantumSupport.Describe(MLKem.IsSupported, PostQuantumSupport.CryptographyLibrary()));
    }

    [Fact]
    public void On_Linux_ml_kem_is_available_from_OpenSSL_3_5()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "OpenSSL is .NET's cryptography library on Linux only.");

        var version = PostQuantumSupport.CryptographyLibrary();
        var parts = version["OpenSSL ".Length..].Split('.');
        var atLeast35 = int.Parse(parts[0], CultureInfo.InvariantCulture) > 3
            || (int.Parse(parts[0], CultureInfo.InvariantCulture) == 3 && int.Parse(parts[1], CultureInfo.InvariantCulture) >= 5);

        PostQuantumSupport.IsAvailable.Should().Be(atLeast35, version);
    }
}
