using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>
/// NFR-09 (ASVS 6.2.12, Q14): when the operator turns on <c>Identity:Password:BreachedPasswordCheck</c>, a new or changed
/// password that appears in a known data breach is turned down, wherever a password is set. A password already refused
/// for its length is not looked up. If the breach list cannot be reached, the password is accepted (fail open).
/// </summary>
internal sealed class BreachedPasswordValidator(BreachedPasswordChecker checker, IOptions<PasswordOptions> rules, IStringLocalizer<SharedResource> l) : IPasswordValidator<NabuUser>
{
    public const string BreachedCode = "PasswordBreached";

    public async Task<IdentityResult> ValidateAsync(UserManager<NabuUser> manager, NabuUser user, string? password)
    {
        if (!checker.IsEnabled || string.IsNullOrEmpty(password) || password.Length < rules.Value.RequiredLength)
        {
            return IdentityResult.Success;
        }

        return await checker.CheckAsync(password, CancellationToken.None) == BreachedPasswordResult.Found
            ? IdentityResult.Failed(new IdentityError
            {
                Code = BreachedCode,
                Description = l["This password has appeared in a data breach, so other people may know it. Choose a different one."],
            })
            : IdentityResult.Success;
    }
}
