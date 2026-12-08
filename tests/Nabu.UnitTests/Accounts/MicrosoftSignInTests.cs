using System.Security.Claims;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Configuration;
using Nabu.Web.Accounts;

namespace Nabu.UnitTests.Accounts;

/// <summary>SEC-16: reading Microsoft identities, tenant rules and start-up validation of the settings.</summary>
public sealed class MicrosoftSignInTests
{
    private const string Tenant = "72f988bf-86f1-41af-91ab-2d7cd011db47";
    private const string ObjectId = "00000000-0000-0000-66f3-3332eca7ea81";

    [Fact]
    public void The_login_key_is_tenant_and_object_id_never_the_email()
    {
        var identity = MicrosoftIdentity.TryRead(Principal(("tid", Tenant), ("oid", ObjectId), ("preferred_username", "ann@contoso.com"), ("name", " Ann ")));

        identity.Should().NotBeNull();
        identity!.ProviderKey.Should().Be($"{Tenant}:{ObjectId}");
        identity.Email.Should().Be("ann@contoso.com");
        identity.DisplayName.Should().Be("Ann");
    }

    [Fact]
    public void Mapped_claim_types_and_upper_case_ids_are_understood()
    {
        var identity = MicrosoftIdentity.TryRead(Principal(
            ("http://schemas.microsoft.com/identity/claims/tenantid", Tenant.ToUpperInvariant()),
            ("http://schemas.microsoft.com/identity/claims/objectidentifier", ObjectId.ToUpperInvariant()),
            (ClaimTypes.Email, "ann@contoso.com")));

        identity!.ProviderKey.Should().Be($"{Tenant}:{ObjectId}");
    }

    [Fact]
    public void A_sign_in_without_tenant_or_object_id_is_rejected()
    {
        MicrosoftIdentity.TryRead(Principal(("tid", Tenant), ("email", "ann@contoso.com"))).Should().BeNull();
        MicrosoftIdentity.TryRead(Principal(("oid", ObjectId))).Should().BeNull();
        MicrosoftIdentity.TryRead(Principal(("tid", "contoso.com"), ("oid", ObjectId))).Should().BeNull();
    }

    [Fact]
    public void A_user_name_that_is_not_an_email_address_is_not_used_as_one()
    {
        var identity = MicrosoftIdentity.TryRead(Principal(("tid", Tenant), ("oid", ObjectId), ("preferred_username", "+44 7700 900123")));

        identity!.Email.Should().BeNull();
    }

    [Theory]
    [InlineData(Tenant, true)]
    [InlineData(EntraTenants.PersonalAccounts, false)]
    [InlineData("9188040D-6C67-4C5B-B112-36A304B66DAD", false)]
    [InlineData("common", false)]
    [InlineData("", false)]
    public void Only_work_or_school_tenants_count_as_organisations(string tenant, bool expected) =>
        EntraTenants.IsOrganisation(tenant).Should().Be(expected);

    [Fact]
    public void The_allow_list_compares_normalised_tenant_ids()
    {
        var options = new MicrosoftAuthenticationOptions { AllowedTenantIds = [Tenant.ToUpperInvariant()] };

        options.IsTenantAllowed(Tenant).Should().BeTrue();
        options.IsTenantAllowed(EntraTenants.PersonalAccounts).Should().BeFalse();
        new MicrosoftAuthenticationOptions().IsTenantAllowed(EntraTenants.PersonalAccounts).Should().BeTrue("an empty list allows every tenant");
    }

    [Theory]
    [InlineData("Viewer", true, WorkspaceRole.Viewer)]
    [InlineData("editor", true, WorkspaceRole.Editor)]
    [InlineData("Admin", true, WorkspaceRole.Admin)]
    [InlineData("Owner", false, WorkspaceRole.Owner)]
    [InlineData("3", false, WorkspaceRole.Owner)]
    [InlineData("Boss", false, WorkspaceRole.Viewer)]
    public void Owner_is_never_a_default_role(string value, bool valid, WorkspaceRole expected)
    {
        var options = new MicrosoftAuthenticationOptions { DefaultRole = value };

        options.TryGetDefaultRole(out var role).Should().Be(valid);
        if (valid)
        {
            role.Should().Be(expected);
        }
    }

    [Fact]
    public void Disabled_or_unconfigured_sign_in_is_not_validated()
    {
        var validator = new MicrosoftSignInOptionsValidator();

        validator.Validate(null, new MicrosoftAuthenticationOptions { Enabled = false, ClientId = "nonsense", DefaultRole = "Owner" }).Succeeded.Should().BeTrue();
        validator.Validate(null, new MicrosoftAuthenticationOptions()).Succeeded.Should().BeTrue("the shipped defaults leave the IDs empty and hide the button");
    }

    [Fact]
    public void A_complete_configuration_is_valid()
    {
        new MicrosoftSignInOptionsValidator().Validate(null, Configured()).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Missing_secret_and_bad_values_are_reported_at_start_up()
    {
        var options = Configured();
        options.ClientSecret = string.Empty;
        options.ClientId = "my-app";
        options.TenantId = "not a tenant";
        options.Instance = "http://login.example.com/";
        options.CallbackPath = "signin-oidc";
        options.AllowedTenantIds = ["contoso.com"];
        options.DefaultRole = "Owner";

        var result = new MicrosoftSignInOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.Failures.Should().HaveCount(7);
        result.FailureMessage.Should().Contain("Authentication__Microsoft__ClientSecret");
    }

    [Theory]
    [InlineData("organizations")]
    [InlineData("common")]
    [InlineData("contoso.onmicrosoft.com")]
    [InlineData(Tenant)]
    public void Tenant_can_be_an_id_a_domain_or_a_multi_tenant_alias(string tenant)
    {
        var options = Configured();
        options.TenantId = tenant;

        new MicrosoftSignInOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void The_button_shows_only_when_enabled_and_given_an_app_registration()
    {
        MicrosoftSignIn.IsConfigured(Configured()).Should().BeTrue();
        MicrosoftSignIn.IsConfigured(new MicrosoftAuthenticationOptions()).Should().BeFalse();
        var disabled = Configured();
        disabled.Enabled = false;
        MicrosoftSignIn.IsConfigured(disabled).Should().BeFalse();
    }

    private static MicrosoftAuthenticationOptions Configured() => new()
    {
        Enabled = true,
        TenantId = "organizations",
        ClientId = "11111111-2222-3333-4444-555555555555",
        ClientSecret = "test-only-secret",
    };

    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));
}
