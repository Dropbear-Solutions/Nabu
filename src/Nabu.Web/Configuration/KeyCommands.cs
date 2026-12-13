using System.Globalization;
using System.Security.Cryptography;
using Nabu.Infrastructure.Security;

namespace Nabu.Web.Configuration;

/// <summary>
/// NFR-09 (ADR 0087): <c>nabu keys new-ml-kem &lt;private-key-file&gt; &lt;public-key-file&gt;</c> writes a new
/// ML-KEM-768 key pair for post-quantum encryption at rest (SEC-10): the private key as PKCS#8 PEM, readable by the
/// current user only on Linux, and the public key as SubjectPublicKeyInfo PEM. It never overwrites a file, needs no
/// settings or database, and prints no key material.
/// </summary>
public static class KeyCommands
{
    public const int Done = 0;
    public const int Failed = 1;
    public const int Usage = 2;
    public const int NotSupported = 3;

    /// <param name="args">The arguments after <c>keys new-ml-kem</c>.</param>
    public static async Task<int> NewMlKemAsync(string[] args, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        if (args.Length != 2 || args.Any(a => a.StartsWith('-') || string.IsNullOrWhiteSpace(a)))
        {
            await output.WriteLineAsync("Usage: keys new-ml-kem <private-key-file> <public-key-file>");
            await output.WriteLineAsync("Writes a new ML-KEM-768 key pair (PEM). It never overwrites a file.");
            return Usage;
        }

        if (!MLKem.IsSupported)
        {
            await output.WriteLineAsync(MlKemKeys.NotSupportedMessage);
            return NotSupported;
        }

        try
        {
            MlKemKeys.WriteNewKeyPair(args[0], args[1]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await output.WriteLineAsync(ex.Message);
            return Failed;
        }

        var readableBy = OperatingSystem.IsWindows() ? "" : " (readable by you only)";
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"Wrote a new ML-KEM-768 private key to {args[0]}{readableBy} and its public key to {args[1]}."));
        await output.WriteLineAsync(
            "To seal stored files with it as well as Storage__Encryption__Key, set Storage__Encryption__MlKemPrivateKeyPath to " +
            "the private key file (or give its contents as the secret Storage__Encryption__MlKemPrivateKey) and restart Nabu.");
        await output.WriteLineAsync(
            "Keep a copy of the private key somewhere safe, apart from the server and its backups: what is sealed with it " +
            "cannot be read without it.");
        return Done;
    }
}
