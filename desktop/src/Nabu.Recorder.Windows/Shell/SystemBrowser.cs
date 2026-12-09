using System.Diagnostics;

namespace Nabu.Recorder.Windows.Shell;

/// <summary>DSK-06: opens a web page in the person's default browser, where they are signed in to Nabu.</summary>
public static class SystemBrowser
{
    /// <summary>Opens <paramref name="address"/>; only http and https addresses are opened.</summary>
    public static void Open(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("Only web addresses are opened.", nameof(address));
        }

        using var process = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
    }
}
