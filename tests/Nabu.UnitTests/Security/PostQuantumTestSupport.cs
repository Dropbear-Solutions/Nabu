using System.Security.Cryptography;

namespace Nabu.UnitTests.Security;

/// <summary>
/// NFR-09 (ADR 0087): tests that need ML-KEM skip where the system has none, as on OpenSSL 3.0. Their classes have
/// PostQuantum in their names, so CI runs them on its own in an image with OpenSSL 3.5 or later.
/// </summary>
internal static class PostQuantumTestSupport
{
    public const string SkipReason =
        "ML-KEM is not supported on this system (it needs OpenSSL 3.5 or later on Linux). Run the PostQuantum tests in " +
        "mcr.microsoft.com/dotnet/sdk:10.0-resolute, as CI does.";

    public static void RequireMlKem() => Assert.SkipUnless(MLKem.IsSupported, SkipReason);

    /// <summary>Skips unless ML-KEM is supported, then makes a new ML-KEM-768 key.</summary>
    public static MLKem NewKey()
    {
        RequireMlKem();
        return MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
    }
}
