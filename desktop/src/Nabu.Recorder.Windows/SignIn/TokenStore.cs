using System.Security.Cryptography;
using System.Text;

namespace Nabu.Recorder.Windows.SignIn;

/// <summary>
/// DSK-06 (ADR 0068): the refresh token for each server, encrypted with DPAPI for the Windows account
/// (<see cref="DataProtectionScope.CurrentUser"/>), in <c>tokens</c> under the recorder's folder. Another account on the
/// computer, or a copy of the file on another computer, cannot decrypt it. Access tokens are kept only in memory.
/// </summary>
public sealed class TokenStore(string root)
{
    private readonly string _folder = Path.Combine(root, "tokens");

    public string? Load(Uri server)
    {
        var file = File(server);
        if (!System.IO.File.Exists(file))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(System.IO.File.ReadAllBytes(file), Entropy(server), DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            // Encrypted for another account or computer: sign in again.
            Delete(server);
            return null;
        }
    }

    public void Save(Uri server, string refreshToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        Directory.CreateDirectory(_folder);
        var file = File(server);
        var temporary = file + ".tmp";
        System.IO.File.WriteAllBytes(temporary, ProtectedData.Protect(Encoding.UTF8.GetBytes(refreshToken), Entropy(server), DataProtectionScope.CurrentUser));
        System.IO.File.Move(temporary, file, overwrite: true);
    }

    public void Delete(Uri server)
    {
        var file = File(server);
        if (System.IO.File.Exists(file))
        {
            System.IO.File.Delete(file);
        }
    }

    /// <summary>A token encrypted for one server cannot be moved to another's file and used there.</summary>
    private static byte[] Entropy(Uri server) => Encoding.UTF8.GetBytes("Nabu desktop recorder\n" + server.AbsoluteUri);

    private string File(Uri server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(server.AbsoluteUri)))[..16];
        return Path.Combine(_folder, name + ".bin");
    }
}
