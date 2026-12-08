using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Email;

namespace Nabu.UnitTests.Email;

/// <summary>ADM-10: email settings are validated at startup with clear messages.</summary>
public sealed class EmailOptionsValidatorTests
{
    private static readonly MicrosoftAuthenticationOptions Microsoft = new()
    {
        TenantId = "common",
        ClientId = "11111111-1111-1111-1111-111111111111",
        ClientSecret = "from-environment",
    };

    [Theory]
    [InlineData("common")]
    [InlineData("organizations")]
    [InlineData("Consumers")]
    public void Graph_needs_a_real_tenant_when_sign_in_is_multi_tenant(string tenant)
    {
        var result = Validate(GraphOptions(), new MicrosoftAuthenticationOptions { TenantId = tenant, ClientId = "id", ClientSecret = "s" });
        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Email:Graph:TenantId");
    }

    [Fact]
    public void Graph_with_an_explicit_tenant_is_valid()
    {
        var options = GraphOptions();
        options.Graph.TenantId = "22222222-2222-2222-2222-222222222222";
        Validate(options, Microsoft).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Graph_uses_the_sign_in_tenant_when_it_is_a_real_tenant()
    {
        var ms = new MicrosoftAuthenticationOptions { TenantId = "contoso.onmicrosoft.com", ClientId = "id", ClientSecret = "s" };
        Validate(GraphOptions(), ms).Succeeded.Should().BeTrue();
        EmailOptionsValidator.GraphTenant(GraphOptions(), ms).Should().Be("contoso.onmicrosoft.com");
    }

    [Fact]
    public void Graph_needs_the_client_secret()
    {
        var options = GraphOptions();
        options.Graph.TenantId = "22222222-2222-2222-2222-222222222222";
        var result = Validate(options, new MicrosoftAuthenticationOptions { ClientId = "id" });
        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("ClientSecret");
    }

    [Fact]
    public void Smtp_needs_a_host()
    {
        var options = new EmailOptions { Provider = EmailProvider.Smtp, FromAddress = "nabu@example.com" };
        Validate(options, Microsoft).FailureMessage.Should().Contain("Email:Smtp:Host");
        options.Smtp.Host = "smtp.example.com";
        Validate(options, Microsoft).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void From_address_must_be_valid()
    {
        var options = new EmailOptions { Provider = EmailProvider.Smtp, FromAddress = "not an address", Smtp = { Host = "smtp" } };
        Validate(options, Microsoft).FailureMessage.Should().Contain("Email:FromAddress");
    }

    private static EmailOptions GraphOptions() => new()
    {
        Provider = EmailProvider.Graph,
        FromAddress = "nabu@example.com",
        Graph = { SenderUserIdOrUpn = "nabu@example.com" },
    };

    private static ValidateOptionsResult Validate(EmailOptions options, MicrosoftAuthenticationOptions microsoft) =>
        new EmailOptionsValidator(Options.Create(microsoft)).Validate(null, options);
}
