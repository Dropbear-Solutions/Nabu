using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Identity;
using Nabu.Web.Accounts;

namespace Nabu.UnitTests.Accounts;

/// <summary>SEC-04 and SEC-18 (ADR 0036): provider names, schemes and the settings checked at start-up.</summary>
public sealed class OpenIdConnectProvidersTests
{
    [Theory]
    [InlineData("keycloak", true)]
    [InlineData("okta-2", true)]
    [InlineData("k", true)]
    [InlineData("Keycloak", false)]
    [InlineData("-keycloak", false)]
    [InlineData("2fa", false)]
    [InlineData("key cloak", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Provider_names_are_short_lower_case_words(string? id, bool valid) =>
        OpenIdConnectProvidersOptions.IsValidId(id).Should().Be(valid);

    [Fact]
    public void A_provider_has_its_own_scheme_and_callback()
    {
        OpenIdConnectProvidersOptions.SchemeFor("Keycloak").Should().Be("oidc-keycloak");
        OpenIdConnectProvidersOptions.CallbackPathFor("keycloak").Should().Be("/signin-oidc-keycloak");
        OpenIdConnectProvidersOptions.IdOf("oidc-keycloak").Should().Be("keycloak");
        OpenIdConnectProvidersOptions.IdOf("Microsoft").Should().BeNull();
        OpenIdConnectProvidersOptions.IdOf("oidc-").Should().BeNull();
        OpenIdConnectProvidersOptions.IdOf(null).Should().BeNull();
    }

    [Fact]
    public void A_complete_provider_is_valid_and_only_enabled_ones_are_offered()
    {
        var options = new OpenIdConnectProvidersOptions
        {
            Providers =
            {
                ["Okta"] = Complete(),
                ["keycloak"] = Complete(),
                ["off"] = new OpenIdConnectProviderOptions { Enabled = false },
            },
        };

        new OpenIdConnectProvidersValidator().Validate(null, options).Succeeded.Should().BeTrue("a switched-off provider is not checked");
        options.Enabled().Select(p => p.Id).Should().Equal("keycloak", "okta");
    }

    [Fact]
    public void Settings_that_would_stop_sign_in_are_reported_naming_the_setting()
    {
        var options = new OpenIdConnectProvidersOptions
        {
            Providers =
            {
                ["sso"] = new OpenIdConnectProviderOptions { Authority = "http://sso.example.com", Scopes = ["openid", "profile"] },
                ["Bad Name"] = Complete(),
            },
        };

        var result = new OpenIdConnectProvidersValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Authentication:OpenIdConnect:Providers:sso:DisplayName")
            .And.Contain("Providers:sso:Authority must be the provider's https issuer URL")
            .And.Contain("Providers:sso:ClientId")
            .And.Contain("Providers:sso:Scopes must include \"email\"")
            .And.Contain("Providers:Bad Name: a provider's name must be");

        var forTests = Complete();
        forTests.Authority = "http://localhost:8080/realms/test";
        forTests.RequireHttpsMetadata = false;
        OpenIdConnectProvidersValidator.Problems("test", forTests).Should().BeEmpty("plain http is allowed only when https metadata is not required");
    }

    [Fact]
    public void The_server_needs_at_least_one_way_to_sign_in()
    {
        var noMicrosoft = Options.Create(new MicrosoftAuthenticationOptions());
        var local = new LocalAccountOptions { Enabled = false };

        new SignInMethodsValidator(noMicrosoft, Options.Create(new OpenIdConnectProvidersOptions())).Validate(null, local)
            .FailureMessage.Should().Contain("Authentication:OpenIdConnect:Providers");
        new SignInMethodsValidator(noMicrosoft, Options.Create(new OpenIdConnectProvidersOptions { Providers = { ["keycloak"] = Complete() } })).Validate(null, local)
            .Succeeded.Should().BeTrue("another provider is a way to sign in");
    }

    [Fact]
    public void The_briefs_array_form_is_read_as_well_as_the_named_form()
    {
        // SEC-04: Authentication:OidcProviders, an array of objects with a Name, next to Authentication:OpenIdConnect:Providers.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:OpenIdConnect:Providers:okta:DisplayName"] = "Okta",
            ["Authentication:OpenIdConnect:Providers:okta:Authority"] = "https://acme.okta.com",
            ["Authentication:OpenIdConnect:Providers:okta:ClientId"] = "nabu",
            ["Authentication:OidcProviders:0:Name"] = "keycloak",
            ["Authentication:OidcProviders:0:Authority"] = "https://sso.example.com/realms/main",
            ["Authentication:OidcProviders:0:ClientId"] = "nabu",
            ["Authentication:OidcProviders:0:ClientSecret"] = "from-environment",
            ["Authentication:OidcProviders:0:Scopes:0"] = "openid",
            ["Authentication:OidcProviders:0:Scopes:1"] = "email",
            ["Authentication:OidcProviders:0:AllowedEmailDomains:0"] = "example.com",
            ["Authentication:OidcProviders:0:AutoProvisionUsers"] = "true",
            ["Authentication:OidcProviders:0:DefaultRole"] = "Editor",
        }).Build();

        var options = OpenIdConnectProvidersOptions.Read(configuration);

        options.Enabled().Select(p => p.Id).Should().Equal("keycloak", "okta");
        var keycloak = options.Find("keycloak")!;
        (keycloak.DisplayName, keycloak.ClientSecret, keycloak.AutoProvisionUsers, keycloak.DefaultRole).Should().Be(("keycloak", "from-environment", true, "Editor"));
        keycloak.AllowedEmailDomains.Should().Equal("example.com");
        keycloak.SectionFor("keycloak").Should().Be("Authentication:OidcProviders:0", "messages name the setting as it was written");
        new OpenIdConnectProvidersValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void An_array_entry_without_a_name_or_with_a_name_already_used_is_reported()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:OpenIdConnect:Providers:keycloak:DisplayName"] = "Keycloak",
            ["Authentication:OidcProviders:0:Name"] = "keycloak",
            ["Authentication:OidcProviders:0:Authority"] = "https://other.example.com",
            ["Authentication:OidcProviders:1:Authority"] = "https://nameless.example.com",
        }).Build();

        var result = new OpenIdConnectProvidersValidator().Validate(null, OpenIdConnectProvidersOptions.Read(configuration));

        result.FailureMessage.Should().Contain("Authentication:OidcProviders:0: the name 'keycloak' is already used")
            .And.Contain("Authentication:OidcProviders:1:Name is empty");
    }

    [Fact]
    public void Domains_roles_and_automatic_joining_are_checked_at_start_up()
    {
        var provider = Complete();
        provider.AllowedEmailDomains = ["example.com", "not a domain"];
        provider.DefaultRole = "Owner";
        provider.AutoProvisionUsers = true;
        OpenIdConnectProvidersValidator.Problems("sso", provider).Should().Contain(p => p.Contains("AllowedEmailDomains must list domain names", StringComparison.Ordinal))
            .And.Contain(p => p.Contains("DefaultRole is 'Owner'", StringComparison.Ordinal));

        var open = Complete();
        open.AutoProvisionUsers = true;
        OpenIdConnectProvidersValidator.Problems("google", open).Should().ContainSingle()
            .Which.Should().Contain("AutoProvisionUsers is true, so Authentication:OpenIdConnect:Providers:google:AllowedEmailDomains must list", "anyone with an account at the provider would join otherwise");

        open.AllowedEmailDomains = ["@Example.COM."];
        OpenIdConnectProvidersValidator.Problems("google", open).Should().BeEmpty();
    }

    [Theory]
    [InlineData("kim@example.com", true, true)]
    [InlineData("Kim@EXAMPLE.com", true, true)]
    [InlineData("kim@sub.example.com", true, false)]
    [InlineData("kim@example.com.evil.test", true, false)]
    [InlineData("kim@example.org", true, false)]
    [InlineData("kim@example.com", false, false)]
    [InlineData(null, true, false)]
    public void Only_verified_addresses_in_an_allowed_domain_may_sign_in(string? email, bool verified, bool allowed)
    {
        var provider = Complete();
        provider.AllowedEmailDomains = ["example.com"];

        provider.IsEmailAllowed(email, verified).Should().Be(allowed);
        Complete().IsEmailAllowed(email, verified).Should().BeTrue("without a list, the domain does not matter");
    }

    [Fact]
    public void The_login_key_holds_the_issuer_so_two_issuers_with_one_subject_never_meet()
    {
        var first = ExternalLoginKeys.For("https://sso.example.com/realms/acme", "248289761001");
        var second = ExternalLoginKeys.For("https://sso.example.com/realms/other", "248289761001");

        first.Should().NotBe(second);
        first.Should().Be(ExternalLoginKeys.For("https://sso.example.com/realms/acme", "248289761001"));
        first.Should().MatchRegex("^[0-9a-f]{16}:248289761001$");
        ExternalLoginKeys.For("https://sso.example.com", new string('x', 255)).Length.Should().BeLessThanOrEqualTo(ExternalLoginKeys.MaxLength);

        // A login from before v1.0 is keyed by the subject alone; a subject shaped like a new key never counts as one.
        ExternalLoginKeys.CanBeLegacyKey("248289761001").Should().BeTrue();
        ExternalLoginKeys.CanBeLegacyKey(first).Should().BeFalse();
        ExternalLoginKeys.CanBeLegacyKey(null).Should().BeFalse();
    }

    private static OpenIdConnectProviderOptions Complete() => new()
    {
        DisplayName = "Company SSO",
        Authority = "https://sso.example.com/realms/acme",
        ClientId = "nabu",
    };
}
