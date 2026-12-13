using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Nabu.Web.Security;

/// <summary>
/// NFR-09 (ADR 0087): whether this system can do ML-KEM (FIPS 203), the post-quantum key encapsulation. .NET's
/// <see cref="MLKem"/> uses OpenSSL 3.5 or later on Linux and CNG on Windows; the Docker image is Ubuntu 26.04 for its
/// OpenSSL 3.5. The server logs this once at start-up, and <c>dotnet Nabu.Web.dll --post-quantum-check</c> prints it and
/// exits 0 when ML-KEM is available and 1 when it is not (CI checks the Docker image with it).
/// </summary>
internal static class PostQuantumSupport
{
    public static bool IsAvailable => MLKem.IsSupported;

    /// <summary>"Post-quantum ML-KEM is available on this system (OpenSSL 3.5.5)."</summary>
    public static string Describe() => Describe(IsAvailable, CryptographyLibrary());

    internal static string Describe(bool available, string library) => string.Format(
        CultureInfo.InvariantCulture,
        "Post-quantum ML-KEM is {0} on this system ({1}).",
        available ? "available" : "not available",
        library);

    /// <summary>The library .NET's cryptography uses here: "OpenSSL 3.5.5", "Windows CNG" or the operating system.</summary>
    public static string CryptographyLibrary()
    {
        if (OperatingSystem.IsWindows())
        {
            return "Windows CNG";
        }

        if (OperatingSystem.IsLinux())
        {
            return "OpenSSL " + OpenSslVersion(SafeEvpPKeyHandle.OpenSslVersion);
        }

        return RuntimeInformation.OSDescription;
    }

    /// <summary>OpenSSL's version number as text: 0x30500050 is 3.5.5 (3.x: MNN00PP0), 0x1010117F is 1.1.1w.</summary>
    internal static string OpenSslVersion(long number)
    {
        var major = (number >> 28) & 0xF;
        var minor = (number >> 20) & 0xFF;
        if (major >= 3)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{(number >> 4) & 0xFF}");
        }

        var fix = (number >> 12) & 0xFF;
        var letter = (number >> 4) & 0xFF;
        return string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{fix}")
            + (letter > 0 ? new string((char)('a' + letter - 1), 1) : "");
    }
}
