using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nabu.Core.Accounts;
using Nabu.Infrastructure.Identity;

namespace Nabu.UnitTests.Accounts;

/// <summary>SEC-17, SEC-11: the policy is bound from configuration, validated at start-up and copied into Identity.</summary>
public sealed class IdentityPolicyTests
{
    [Fact]
    public void Configuration_flows_into_identity_and_the_rules_service()
    {
        using var services = Build(new() { ["Identity:Password:RequiredLength"] = "16", ["Identity:Password:RequireNonAlphanumeric"] = "true", ["Identity:Lockout:MaxFailedAccessAttempts"] = "3" });

        var identity = services.GetRequiredService<IOptions<IdentityOptions>>().Value;
        identity.Password.RequiredLength.Should().Be(16);
        identity.Password.RequireNonAlphanumeric.Should().BeTrue();
        identity.Lockout.MaxFailedAccessAttempts.Should().Be(3);
        services.GetRequiredService<PasswordRules>().Should().Be(new PasswordRules(16, 1, true, true, true, true));
    }

    [Theory]
    [InlineData("Identity:Password:RequiredLength", "6", "Identity:Password:RequiredLength is 6; it must be at least 8.")]
    [InlineData("Identity:Password:RequiredLength", "500", "Identity:Password:RequiredLength is 500; it must be at most 128.")]
    [InlineData("Identity:Password:RequiredUniqueChars", "20", "Identity:Password:RequiredUniqueChars is 20; it must be between 0 and RequiredLength (8).")]
    [InlineData("Identity:Lockout:MaxFailedAccessAttempts", "0", "Identity:Lockout:MaxFailedAccessAttempts is 0; it must be between 1 and 100.")]
    [InlineData("Identity:Lockout:DefaultLockoutTimeSpan", "00:00:05", "Identity:Lockout:DefaultLockoutTimeSpan is 00:00:05; it must be between 00:01:00 and 30.00:00:00.")]
    public void Unsafe_settings_fail_validation_with_a_message_naming_the_setting(string key, string value, string message)
    {
        using var services = Build(new() { ["Identity:Password:RequiredLength"] = "8", [key] = value });

        var read = () => services.GetRequiredService<IOptions<IdentityOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain(message);
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddNabuIdentityPolicy(configuration).BuildServiceProvider();
    }
}
