using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Email;
using Nabu.Web.Accounts;

namespace Nabu.UnitTests.Configuration;

/// <summary>SEC-19 and ADM-11 (ADR 0039): certificate credentials for the Entra app registration, and how soon they expire.</summary>
public sealed class EntraCredentialsTests : IDisposable
{
    private const string ClientId = "11111111-2222-3333-4444-555555555555";
    private const string Password = "pfx-pa55word";

    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 30, 0, TimeSpan.Zero);

    private readonly string _folder = Directory.CreateTempSubdirectory("nabu-entra-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_pfx_file_loads_with_its_private_key()
    {
        using var original = Rsa(Now.AddDays(-1), Now.AddYears(1));
        var path = WritePfx(original, Password);

        using var loaded = EntraCredentials.Load(new EntraCertificateOptions { Path = path, Password = Password });

        loaded.Thumbprint.Should().Be(original.Thumbprint);
        loaded.HasPrivateKey.Should().BeTrue();
    }

    [Fact]
    public void A_wrong_password_names_the_setting_and_never_the_password()
    {
        using var original = Rsa(Now.AddDays(-1), Now.AddYears(1));
        var path = WritePfx(original, Password);

        var load = () => EntraCredentials.Load(new EntraCertificateOptions { Path = path, Password = "not-the-password" });

        load.Should().Throw<EntraCertificateException>()
            .Which.Message.Should().Contain("Authentication:Microsoft:Certificate:Password").And.NotContain("not-the-password");
    }

    [Fact]
    public void Unusable_certificates_are_explained()
    {
        Problem(new EntraCertificateOptions { Path = Path.Combine(_folder, "missing.pfx") }).Should().Contain("there is no such file");
        Problem(new EntraCertificateOptions { Path = "a.pfx", Thumbprint = "AB" }).Should().Contain("not both");
        Problem(new EntraCertificateOptions { Thumbprint = "AB", StoreLocation = "Desk" }).Should().Contain("CurrentUser or LocalMachine");

        using var original = Rsa(Now.AddDays(-1), Now.AddYears(1));
        var publicOnly = Path.Combine(_folder, "public.pfx");
        using (var certificate = X509CertificateLoader.LoadCertificate(original.RawData))
        {
            File.WriteAllBytes(publicOnly, certificate.Export(X509ContentType.Pfx));
        }

        Problem(new EntraCertificateOptions { Path = publicOnly }).Should().Contain("no private key");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var elliptic = new CertificateRequest("CN=Nabu EC test", key, HashAlgorithmName.SHA256).CreateSelfSigned(Now.AddDays(-1), Now.AddYears(1));
        Problem(new EntraCertificateOptions { Path = WritePfx(elliptic, string.Empty) }).Should().Contain("RSA");
    }

    [Fact]
    public void A_certificate_in_the_current_users_store_loads_by_its_thumbprint_SEC_19()
    {
        using var original = Rsa(Now.AddDays(-1), Now.AddYears(1));
        using var stored = new StoredCertificate(original);
        // As copied from the certificate's details in Windows: lower case, in pairs.
        var copied = string.Join(' ', original.Thumbprint.ToLowerInvariant().Chunk(2).Select(pair => new string(pair)));

        using var loaded = EntraCredentials.Load(new EntraCertificateOptions { Thumbprint = copied, StoreLocation = "CurrentUser" });

        loaded.Thumbprint.Should().Be(original.Thumbprint);
        loaded.GetRSAPrivateKey().Should().NotBeNull("Entra ID needs the certificate's private key to sign with");

        // As the server loads it from its settings: once, then kept; its expiry is the certificate's.
        var options = new MicrosoftAuthenticationOptions
        {
            TenantId = "organizations",
            ClientId = ClientId,
            Certificate = new EntraCertificateOptions { Thumbprint = original.Thumbprint },
        };
        using var credentials = Credentials(options);
        credentials.Kind.Should().Be(EntraCredentialKind.Certificate);
        credentials.Certificate!.Thumbprint.Should().Be(original.Thumbprint);
        credentials.Certificate.Should().BeSameAs(credentials.Certificate);
        var status = credentials.Status()!;
        (status.Kind, status.Thumbprint, status.Urgency).Should().Be((EntraCredentialKind.Certificate, original.Thumbprint, EntraCredentialUrgency.None));
    }

    [Fact]
    public void A_thumbprint_the_store_does_not_have_with_a_key_is_explained_SEC_19()
    {
        // Something is in the store, so it exists, but not the certificate asked for.
        using var other = Rsa(Now.AddDays(-1), Now.AddYears(1));
        using var stored = new StoredCertificate(other);
        var missing = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));

        Problem(new EntraCertificateOptions { Thumbprint = missing })
            .Should().Be($"No certificate with the thumbprint {missing} is in the CurrentUser 'Personal' (My) store.");

        // There, but without its private key: Nabu could not sign with it.
        using var withKey = Rsa(Now.AddDays(-1), Now.AddYears(1));
        using var publicOnly = X509CertificateLoader.LoadCertificate(withKey.RawData);
        using var storedPublic = new StoredCertificate(publicOnly);
        Problem(new EntraCertificateOptions { Thumbprint = withKey.Thumbprint })
            .Should().Be($"The certificate {withKey.Thumbprint} in the CurrentUser store has no private key that Nabu can use: give the account Nabu runs as access to it.");
    }

    [Fact]
    public void A_thumbprint_in_a_store_the_server_cannot_open_is_explained_and_stops_start_up_SEC_19()
    {
        // Linux has no LocalMachine "Personal" store (on Windows the certificate is simply not there): either way the
        // message names the setting, and the start-up check reports it rather than failing with the platform's error.
        var missing = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var settings = new EntraCertificateOptions { Thumbprint = missing, StoreLocation = "LocalMachine" };

        Problem(settings).Should().StartWith($"No certificate with the thumbprint {missing} is in the LocalMachine 'Personal' (My) store");

        var options = Configured();
        options.ClientSecret = string.Empty;
        options.Certificate = settings;
        new MicrosoftSignInOptionsValidator().Validate(null, options).FailureMessage.Should().Contain($"No certificate with the thumbprint {missing}");
    }

    [Theory]
    [InlineData("AB CD:ef 01", "ABCDEF01")]
    [InlineData("‎ab12", "AB12")]
    [InlineData(null, "")]
    public void Thumbprints_copied_from_windows_are_normalised(string? copied, string expected) =>
        EntraCredentials.NormalizeThumbprint(copied).Should().Be(expected);

    [Theory]
    [InlineData(45, EntraCredentialUrgency.None, 45)]
    [InlineData(30, EntraCredentialUrgency.Soon, 30)]
    [InlineData(8, EntraCredentialUrgency.Soon, 8)]
    [InlineData(7, EntraCredentialUrgency.Urgent, 7)]
    [InlineData(1, EntraCredentialUrgency.Urgent, 1)]
    [InlineData(0, EntraCredentialUrgency.Expired, 0)]
    [InlineData(-3, EntraCredentialUrgency.Expired, 0)]
    public void A_client_secret_counts_down_from_its_expiry_day(int daysAway, EntraCredentialUrgency urgency, int daysLeft)
    {
        // The secret expires at the start of its day (UTC); "now" is 09:30.
        var options = SecretOptions(DateOnly.FromDateTime(Now.UtcDateTime).AddDays(daysAway));

        var status = Credentials(options).Status();

        status.Should().NotBeNull();
        (status!.Kind, status.Urgency, status.DaysLeft).Should().Be((EntraCredentialKind.ClientSecret, urgency, daysLeft));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("2027-06-30", "2027-06-30")]
    public void The_expiry_day_binds_from_configuration_and_an_empty_value_means_none(string value, string? expected)
    {
        // Docker Compose passes the setting through empty when .env leaves it out.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Authentication:Microsoft:ClientSecretExpiresOn"] = value })
            .Build();

        var options = configuration.GetSection(MicrosoftAuthenticationOptions.SectionName).Get<MicrosoftAuthenticationOptions>() ?? new();

        options.ClientSecretExpiresOn.Should().Be(expected is null ? null : DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Without_an_expiry_day_a_secret_is_never_flagged()
    {
        var status = Credentials(SecretOptions(null)).Status();

        (status!.ExpiresOn, status.Urgency).Should().Be(((DateTimeOffset?)null, EntraCredentialUrgency.None));
    }

    [Fact]
    public void A_certificate_counts_down_from_its_own_expiry()
    {
        using var original = Rsa(Now.AddYears(-1), Now.AddDays(5));
        var options = new MicrosoftAuthenticationOptions
        {
            TenantId = "organizations",
            ClientId = ClientId,
            Certificate = new EntraCertificateOptions { Path = WritePfx(original, Password), Password = Password },
        };
        using var credentials = Credentials(options);

        var status = credentials.Status();

        status!.Kind.Should().Be(EntraCredentialKind.Certificate);
        status.Urgency.Should().Be(EntraCredentialUrgency.Urgent);
        status.Thumbprint.Should().Be(original.Thumbprint);
        status.ExpiresOn.Should().BeCloseTo(new DateTimeOffset(original.NotAfter.ToUniversalTime(), TimeSpan.Zero), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void The_credential_matters_only_when_sign_in_or_graph_email_uses_it()
    {
        var unused = SecretOptions(null);
        unused.Enabled = false;
        Credentials(unused, EmailProvider.Smtp).IsConfigured.Should().BeFalse();
        Credentials(unused, EmailProvider.Graph).IsConfigured.Should().BeTrue("Graph email still uses the app registration");
        Credentials(SecretOptions(null), EmailProvider.Smtp).IsConfigured.Should().BeTrue();
        Credentials(new MicrosoftAuthenticationOptions(), EmailProvider.Graph).Status().Should().BeNull("there is no app registration");
    }

    [Fact]
    public async Task A_client_assertion_is_signed_by_the_certificate_for_the_token_endpoint()
    {
        using var certificate = Rsa(Now.AddDays(-1), Now.AddYears(1));
        const string endpoint = "https://login.microsoftonline.com/organizations/oauth2/v2.0/token";

        var assertion = EntraClientAssertion.Create(certificate, ClientId, endpoint, Now);

        var token = new JsonWebToken(assertion);
        (token.Issuer, token.Subject, token.Audiences.Single()).Should().Be((ClientId, ClientId, endpoint));
        token.Id.Should().NotBeNullOrEmpty();
        token.ValidTo.Should().Be(Now.UtcDateTime + EntraClientAssertion.Lifetime);
        token.TryGetHeaderValue<string>("x5t", out var x5t).Should().BeTrue("Entra ID finds the certificate by its thumbprint");
        x5t.Should().Be(Base64UrlEncoder.Encode(certificate.GetCertHash()));
        using var publicPart = X509CertificateLoader.LoadCertificate(certificate.RawData);
        var validation = await new JsonWebTokenHandler().ValidateTokenAsync(assertion, new TokenValidationParameters
        {
            ValidIssuer = ClientId,
            ValidAudience = endpoint,
            IssuerSigningKey = new X509SecurityKey(publicPart),
            ValidateLifetime = false,
        });
        validation.IsValid.Should().BeTrue(validation.Exception?.Message);
    }

    [Fact]
    public void The_code_is_redeemed_with_the_assertion_instead_of_a_secret()
    {
        using var original = Rsa(Now.AddDays(-1), Now.AddYears(1));
        var options = new MicrosoftAuthenticationOptions
        {
            TenantId = "organizations",
            ClientId = ClientId,
            Certificate = new EntraCertificateOptions { Path = WritePfx(original, Password), Password = Password },
        };
        using var credentials = Credentials(options);
        var oidc = new OpenIdConnectOptions
        {
            ClientId = ClientId,
            Configuration = new OpenIdConnectConfiguration { TokenEndpoint = "https://login.example.com/token" },
        };
        var context = new AuthorizationCodeReceivedContext(
            new DefaultHttpContext(),
            new AuthenticationScheme("Microsoft", "Microsoft", typeof(OpenIdConnectHandler)),
            oidc,
            new AuthenticationProperties())
        {
            TokenEndpointRequest = new OpenIdConnectMessage { ClientId = ClientId, ClientSecret = "left-over", Code = "abc" },
        };

        EntraClientAssertion.Apply(context, credentials, new FakeTimeProvider(Now));

        context.TokenEndpointRequest.ClientSecret.Should().BeNull();
        context.TokenEndpointRequest.ClientAssertionType.Should().Be(EntraClientAssertion.AssertionType);
        new JsonWebToken(context.TokenEndpointRequest.ClientAssertion).Audiences.Should().Equal("https://login.example.com/token");
    }

    [Fact]
    public void Sign_in_needs_exactly_one_credential_that_works()
    {
        var validator = new MicrosoftSignInOptionsValidator();
        using var original = Rsa(Now.AddDays(-1), Now.AddYears(1));
        var good = new EntraCertificateOptions { Path = WritePfx(original, Password), Password = Password };

        var both = Configured();
        both.Certificate = good;
        validator.Validate(null, both).FailureMessage.Should().Contain("not both");

        var certificateOnly = Configured();
        certificateOnly.ClientSecret = string.Empty;
        certificateOnly.Certificate = good;
        validator.Validate(null, certificateOnly).Succeeded.Should().BeTrue();

        certificateOnly.Certificate = new EntraCertificateOptions { Path = good.Path, Password = "wrong" };
        validator.Validate(null, certificateOnly).FailureMessage.Should().Contain("could not be read");

        var neither = Configured();
        neither.ClientSecret = string.Empty;
        validator.Validate(null, neither).FailureMessage.Should().Contain("Certificate:Path").And.Contain("Authentication__Microsoft__ClientSecret");
    }

    [Fact]
    public void The_briefs_certificate_names_are_read_as_well_as_nabus()
    {
        // SEC-19: Authentication:Microsoft:ClientCertificate with Source File or Store; the Certificate names still work.
        using var original = Rsa(Now.AddDays(-1), Now.AddYears(1));
        var path = WritePfx(original, Password);
        var file = Bind(new()
        {
            ["Authentication:Microsoft:ClientCertificate:Source"] = "File",
            ["Authentication:Microsoft:ClientCertificate:Path"] = path,
            ["Authentication:Microsoft:ClientCertificate:Password"] = Password,
        });
        file.TenantId = "organizations";
        file.ClientId = ClientId;
        file.AliasProblems.Should().BeEmpty();
        (file.Certificate.Path, file.Certificate.Password).Should().Be((path, Password));
        using (var credentials = Credentials(file))
        {
            credentials.Kind.Should().Be(EntraCredentialKind.Certificate);
            credentials.Status()!.Thumbprint.Should().Be(original.Thumbprint);
        }

        var store = Bind(new()
        {
            ["Authentication:Microsoft:ClientCertificate:Source"] = "Store",
            ["Authentication:Microsoft:ClientCertificate:Thumbprint"] = "AB CD",
            ["Authentication:Microsoft:ClientCertificate:StoreLocation"] = "LocalMachine",
        });
        (store.Certificate.Thumbprint, store.Certificate.StoreLocation).Should().Be(("AB CD", "LocalMachine"));

        var older = Bind(new() { ["Authentication:Microsoft:Certificate:Path"] = path, ["Authentication:Microsoft:ClientCertificate:Source"] = "None" });
        (older.Certificate.Path, older.AliasProblems.Count).Should().Be((path, 0), "the older names keep working");
    }

    [Fact]
    public void The_same_setting_under_both_names_is_reported()
    {
        var validator = new MicrosoftSignInOptionsValidator();

        var both = Bind(new()
        {
            ["Authentication:Microsoft:Certificate:Path"] = "/run/secrets/a.pfx",
            ["Authentication:Microsoft:ClientCertificate:Source"] = "File",
            ["Authentication:Microsoft:ClientCertificate:Path"] = "/run/secrets/b.pfx",
        });
        validator.Validate(null, both).FailureMessage.Should().Contain("ClientCertificate").And.Contain("not both");

        var unknown = Bind(new() { ["Authentication:Microsoft:ClientCertificate:Source"] = "Vault" });
        validator.Validate(null, unknown).FailureMessage.Should().Contain("use None, File or Store");

        var noPath = Bind(new() { ["Authentication:Microsoft:ClientCertificate:Source"] = "File" });
        validator.Validate(null, noPath).FailureMessage.Should().Contain("ClientCertificate:Path");

        var twoExpiries = Bind(new()
        {
            ["Authentication:Microsoft:ClientSecretExpiresOn"] = "2027-06-30",
            ["Authentication:Microsoft:ClientSecretExpiresUtc"] = "2027-06-30T00:00:00Z",
        });
        validator.Validate(null, twoExpiries).FailureMessage.Should().Contain("ClientSecretExpiresUtc or ClientSecretExpiresOn");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("2027-06-30T12:00:00Z", "2027-06-30T12:00:00+00:00")]
    [InlineData("2027-06-30T14:00:00+02:00", "2027-06-30T12:00:00+00:00")]
    public void The_briefs_expiry_is_an_exact_utc_time(string? value, string? expected)
    {
        // ADM-11: Authentication:Microsoft:ClientSecretExpiresUtc, as well as ClientSecretExpiresOn (a day).
        var options = Bind(new() { ["Authentication:Microsoft:ClientSecretExpiresUtc"] = value });
        options.TenantId = "organizations";
        options.ClientId = ClientId;
        options.ClientSecret = "from-environment";

        var status = Credentials(options).Status()!;

        status.ExpiresOn.Should().Be(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void The_daily_notice_has_one_id_per_day_and_expiry()
    {
        var expires = Now.AddDays(3);
        var today = DateOnly.FromDateTime(Now.UtcDateTime);

        var first = EntraCredentialExpiryTask.NoticeId(expires, today);

        EntraCredentialExpiryTask.NoticeId(expires, today).Should().Be(first);
        EntraCredentialExpiryTask.NoticeId(expires, today.AddDays(1)).Should().NotBe(first);
        EntraCredentialExpiryTask.NoticeId(expires.AddDays(90), today).Should().NotBe(first, "a renewed credential starts its own count");
    }

    /// <summary>Binds the settings as the server does (Nabu.Infrastructure's AddEmail), aliases resolved.</summary>
    private static MicrosoftAuthenticationOptions Bind(Dictionary<string, string?> settings) =>
        (new ConfigurationBuilder().AddInMemoryCollection(settings).Build()
            .GetSection(MicrosoftAuthenticationOptions.SectionName).Get<MicrosoftAuthenticationOptions>() ?? new()).ResolveAliases();

    private static MicrosoftAuthenticationOptions Configured() => new()
    {
        TenantId = "organizations",
        ClientId = ClientId,
        ClientSecret = "from-environment",
    };

    private static MicrosoftAuthenticationOptions SecretOptions(DateOnly? expires) => new()
    {
        TenantId = "organizations",
        ClientId = ClientId,
        ClientSecret = "from-environment",
        ClientSecretExpiresOn = expires,
    };

    private static EntraCredentials Credentials(MicrosoftAuthenticationOptions options, EmailProvider provider = EmailProvider.Smtp) =>
        new(Options.Create(options), Options.Create(new EmailOptions { Provider = provider }), new FakeTimeProvider(Now));

    private static X509Certificate2 Rsa(DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var key = RSA.Create(2048);
        return new CertificateRequest("CN=Nabu test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(notBefore, notAfter);
    }

    private string WritePfx(X509Certificate2 certificate, string password)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".pfx");
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
        return path;
    }

    private static string Problem(EntraCertificateOptions options)
    {
        var load = () => EntraCredentials.Load(options);
        return load.Should().Throw<EntraCertificateException>().Which.Message;
    }

    /// <summary>
    /// SEC-19: a certificate in the current user's "Personal" (My) store for the life of a test. On Linux .NET keeps that
    /// store as files under the home folder, so the test runs there too; the certificate is removed again afterwards.
    /// </summary>
    private sealed class StoredCertificate : IDisposable
    {
        private readonly X509Certificate2 _certificate;

        public StoredCertificate(X509Certificate2 certificate)
        {
            // The store keeps its own copy, so the key must be one it can export and keep.
            _certificate = certificate.HasPrivateKey
                ? X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet)
                : X509CertificateLoader.LoadCertificate(certificate.RawData);
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(_certificate);
        }

        public void Dispose()
        {
            using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
            {
                store.Open(OpenFlags.ReadWrite);
                store.Remove(_certificate);
            }

            _certificate.Dispose();
        }
    }
}
