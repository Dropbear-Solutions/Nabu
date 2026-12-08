using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>NFR-09 (ADR 0073, ASVS 6.5.2): recovery codes are stored as salted hashes, and codes from before v1.0 still work.</summary>
public sealed class RecoveryCodeStorageTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Recovery_codes_are_kept_as_hashes_and_each_works_once_whatever_its_case()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        using (var owner = new TestBrowser(factory))
        {
            await owner.SetupOwnerAsync(factory);
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var user = (await users.FindByEmailAsync("owner@example.com"))!;
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))!.ToList();

        var stored = await StoredAsync(scope, users, user);
        stored.Should().HaveCount(10).And.OnlyContain(s => s.StartsWith(RecoveryCodeHash.Prefix, StringComparison.Ordinal));
        string.Join(';', stored).Should().NotContainAny(codes);

        (await users.RedeemTwoFactorRecoveryCodeAsync(user, "  " + codes[3].ToLowerInvariant() + " ")).Succeeded.Should().BeTrue();
        (await users.RedeemTwoFactorRecoveryCodeAsync(user, codes[3])).Succeeded.Should().BeFalse("a code works once");
        (await users.RedeemTwoFactorRecoveryCodeAsync(user, "XXXXX-XXXXX")).Succeeded.Should().BeFalse();
        (await users.CountRecoveryCodesAsync(user)).Should().Be(9);
    }

    [Fact]
    public async Task Codes_stored_before_v1_0_still_work_and_are_hashed_when_one_is_used()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        using (var owner = new TestBrowser(factory))
        {
            await owner.SetupOwnerAsync(factory);
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var user = (await users.FindByEmailAsync("owner@example.com"))!;
        var protector = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Nabu.TwoFactor.v1");
        await users.SetAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, NabuUserStore.RecoveryCodesName, protector.Protect("AB12C-DE34F;GH56J-KL78M"));
        (await users.CountRecoveryCodesAsync(user)).Should().Be(2);

        (await users.RedeemTwoFactorRecoveryCodeAsync(user, "ab12c-de34f")).Succeeded.Should().BeTrue();

        (await StoredAsync(scope, users, user)).Should().ContainSingle().Which.Should().StartWith(RecoveryCodeHash.Prefix);
        (await users.RedeemTwoFactorRecoveryCodeAsync(user, "GH56J-KL78M")).Succeeded.Should().BeTrue();
        (await users.CountRecoveryCodesAsync(user)).Should().Be(0);
    }

    private static async Task<IReadOnlyList<string>> StoredAsync(AsyncServiceScope scope, UserManager<NabuUser> users, NabuUser user)
    {
        var protector = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Nabu.TwoFactor.v1");
        var token = await users.GetAuthenticationTokenAsync(user, NabuUserStore.TokenProvider, NabuUserStore.RecoveryCodesName);
        return protector.Unprotect(token!).Split(';');
    }
}
