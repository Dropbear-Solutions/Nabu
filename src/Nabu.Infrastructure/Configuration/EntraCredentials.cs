using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;

namespace Nabu.Infrastructure.Configuration;

/// <summary>How Nabu proves to Entra ID that it is the app registration: a client secret, or a certificate (SEC-19).</summary>
public enum EntraCredentialKind
{
    ClientSecret,
    Certificate,
}

/// <summary>How close the app registration's credential is to expiring (ADM-11, ADR 0039).</summary>
public enum EntraCredentialUrgency
{
    /// <summary>More than <see cref="EntraCredentials.BannerDays"/> days left, or the expiry is not known.</summary>
    None,

    /// <summary>At most <see cref="EntraCredentials.BannerDays"/> days left: admins see a banner.</summary>
    Soon,

    /// <summary>At most <see cref="EntraCredentials.EmailDays"/> days left: admins are also emailed every day.</summary>
    Urgent,

    /// <summary>Expired: Microsoft sign-in and Graph email have stopped working.</summary>
    Expired,
}

/// <summary>The credential in use and when it expires (null when not known).</summary>
public sealed record EntraCredentialStatus(EntraCredentialKind Kind, DateTimeOffset? ExpiresOn, EntraCredentialUrgency Urgency, int? DaysLeft, string? Thumbprint);

/// <summary>A certificate setting that cannot be used, with a message naming the setting (never the password).</summary>
public sealed class EntraCertificateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// SEC-19 and ADM-11 (ADR 0039): the credential of the Entra app registration used for Microsoft sign-in and Graph
/// email. A certificate (a PFX file, or a thumbprint in the Windows certificate store) is loaded once and kept for the
/// life of the process; replacing it needs a restart. Its expiry is read from the certificate; a client secret's comes
/// from <see cref="MicrosoftAuthenticationOptions.SecretExpiresUtc"/> (<c>ClientSecretExpiresOn</c> or <c>ClientSecretExpiresUtc</c>).
/// </summary>
public sealed class EntraCredentials(IOptions<MicrosoftAuthenticationOptions> options, IOptions<Email.EmailOptions> email, TimeProvider time) : IDisposable
{
    /// <summary>ADM-11: admins see a banner from this many days before the credential expires.</summary>
    public const int BannerDays = 30;

    /// <summary>ADM-11: admins are emailed every day from this many days before.</summary>
    public const int EmailDays = 7;

    private readonly Lazy<X509Certificate2?> _certificate = new(() => options.Value.Certificate.IsSet ? Load(options.Value.Certificate) : null);

    /// <summary>
    /// Whether the app registration is in use, with a credential: for Microsoft sign-in (enabled, with a client and
    /// tenant ID) or for sending email through Graph.
    /// </summary>
    public bool IsConfigured
    {
        get
        {
            var ms = options.Value;
            var hasCredential = !string.IsNullOrWhiteSpace(ms.ClientId) && (ms.Certificate.IsSet || !string.IsNullOrWhiteSpace(ms.ClientSecret));
            var signIn = ms.Enabled && !string.IsNullOrWhiteSpace(ms.TenantId);
            return hasCredential && (signIn || email.Value.Provider == Email.EmailProvider.Graph);
        }
    }

    public EntraCredentialKind Kind => options.Value.Certificate.IsSet ? EntraCredentialKind.Certificate : EntraCredentialKind.ClientSecret;

    /// <summary>The certificate, when one is configured; loading it the first time. Throws <see cref="EntraCertificateException"/> when it cannot be used.</summary>
    public X509Certificate2? Certificate => _certificate.Value;

    /// <summary>The credential in use and how soon it expires, or null when the app registration is not set up.</summary>
    public EntraCredentialStatus? Status()
    {
        if (!IsConfigured)
        {
            return null;
        }

        DateTimeOffset? expires;
        string? thumbprint = null;
        if (Kind == EntraCredentialKind.Certificate)
        {
            try
            {
                var certificate = Certificate!;
                expires = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                thumbprint = certificate.Thumbprint;
            }
            catch (EntraCertificateException)
            {
                // Reported at start-up (MicrosoftSignInOptionsValidator); nothing to count down here.
                return new EntraCredentialStatus(EntraCredentialKind.Certificate, null, EntraCredentialUrgency.None, null, null);
            }
        }
        else
        {
            expires = options.Value.SecretExpiresUtc;
        }

        if (expires is not { } expiresOn)
        {
            return new EntraCredentialStatus(Kind, null, EntraCredentialUrgency.None, null, thumbprint);
        }

        var left = expiresOn - time.GetUtcNow();
        // Rounded up: with half a day left the credential expires "tomorrow", not "in 0 days".
        var days = (int)Math.Ceiling(left.TotalDays);
        var urgency = left <= TimeSpan.Zero ? EntraCredentialUrgency.Expired
            : left <= TimeSpan.FromDays(EmailDays) ? EntraCredentialUrgency.Urgent
            : left <= TimeSpan.FromDays(BannerDays) ? EntraCredentialUrgency.Soon
            : EntraCredentialUrgency.None;
        return new EntraCredentialStatus(Kind, expiresOn, urgency, Math.Max(days, 0), thumbprint);
    }

    /// <summary>
    /// Loads the certificate with its private key from the PFX file, or from the "My" store of the current user or the
    /// machine by thumbprint. Throws <see cref="EntraCertificateException"/> with a message naming the setting.
    /// </summary>
    public static X509Certificate2 Load(EntraCertificateOptions settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        const string Section = MicrosoftAuthenticationOptions.SectionName + ":Certificate";
        if (!string.IsNullOrWhiteSpace(settings.Path) && !string.IsNullOrWhiteSpace(settings.Thumbprint))
        {
            throw new EntraCertificateException($"Set either {Section}:Path or {Section}:Thumbprint, not both.");
        }

        X509Certificate2 certificate;
        if (!string.IsNullOrWhiteSpace(settings.Path))
        {
            if (!File.Exists(settings.Path))
            {
                throw new EntraCertificateException($"{Section}:Path is '{settings.Path}', but there is no such file (mount the PFX file there, readable by the user Nabu runs as).");
            }

            try
            {
                // Ephemeral keys never touch the disk; macOS cannot use them.
                var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
                certificate = X509CertificateLoader.LoadPkcs12FromFile(settings.Path, string.IsNullOrEmpty(settings.Password) ? null : settings.Password, flags);
            }
            catch (CryptographicException ex)
            {
                throw new EntraCertificateException(
                    $"The certificate in {Section}:Path could not be read: it must be a PFX (PKCS #12) file, and {Section}:Password (from the environment variable Authentication__Microsoft__Certificate__Password) must be its password.",
                    ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new EntraCertificateException($"{Section}:Path is '{settings.Path}', but Nabu may not read that file: make it readable by the user Nabu runs as.", ex);
            }
        }
        else
        {
            if (!Enum.TryParse<StoreLocation>(settings.StoreLocation, ignoreCase: true, out var location) || int.TryParse(settings.StoreLocation, out _))
            {
                throw new EntraCertificateException($"{Section}:StoreLocation is '{settings.StoreLocation}'; use CurrentUser or LocalMachine.");
            }

            var thumbprint = NormalizeThumbprint(settings.Thumbprint);
            X509Certificate2Collection found;
            try
            {
                using var store = new X509Store(StoreName.My, location);
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            }
            catch (CryptographicException ex)
            {
                // SEC-19: outside Windows there is no LocalMachine "Personal" store, and a user's exists only once .NET has
                // put a certificate in it. Name the setting, as for every other certificate problem, rather than fail with
                // the platform's words.
                throw new EntraCertificateException(
                    $"No certificate with the thumbprint {thumbprint} is in the {location} 'Personal' (My) store: this server cannot open that store ({ex.Message}). Outside Windows, use {Section}:Path with a PFX file instead.",
                    ex);
            }

            certificate = found.FirstOrDefault(c => c.HasPrivateKey)
                ?? throw new EntraCertificateException(found.Count == 0
                    ? $"No certificate with the thumbprint {thumbprint} is in the {location} 'Personal' (My) store."
                    : $"The certificate {thumbprint} in the {location} store has no private key that Nabu can use: give the account Nabu runs as access to it.");
            foreach (var other in found.Where(c => !ReferenceEquals(c, certificate)))
            {
                other.Dispose();
            }
        }

        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new EntraCertificateException($"The certificate in {Section}:Path has no private key: export it from Windows or OpenSSL as a PFX that includes the private key.");
        }

        if (certificate.GetRSAPrivateKey() is null)
        {
            certificate.Dispose();
            throw new EntraCertificateException("Entra ID needs an RSA certificate; the configured certificate uses another kind of key.");
        }

        return certificate;
    }

    /// <summary>A thumbprint as hexadecimal digits only, upper case (as copied from Windows, with spaces or colons).</summary>
    public static string NormalizeThumbprint(string? thumbprint) =>
        new([.. (thumbprint ?? string.Empty).Where(Uri.IsHexDigit).Select(char.ToUpperInvariant)]);

    public void Dispose()
    {
        if (_certificate.IsValueCreated)
        {
            _certificate.Value?.Dispose();
        }
    }
}
