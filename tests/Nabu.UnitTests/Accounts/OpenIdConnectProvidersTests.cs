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

    private static OpenIdConnectProviderOptions Complete() => new()
    {
        DisplayName = "Company SSO",
        Authority = "https://sso.example.com/realms/acme",
        ClientId = "nabu",
    };
}
