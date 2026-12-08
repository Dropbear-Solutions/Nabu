using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Localization;
using Nabu.Core.Accounts;
using Nabu.Infrastructure.Identity;

namespace Nabu.Web.Accounts;

/// <summary>
/// NFR-09 (ADR 0073): turns down passwords that are easy to guess (ASVS 6.2.4 and 6.2.11) wherever a password is set:
/// signing up, the first-run setup, accepting an invitation, resetting, changing or adding a password.
/// </summary>
internal sealed class GuessablePasswordValidator(PasswordBlockList blockList, IStringLocalizer<SharedResource> l) : IPasswordValidator<NabuUser>
{
    public const string GuessableCode = "PasswordGuessable";
    public const string PersonalCode = "PasswordPersonal";

    public Task<IdentityResult> ValidateAsync(UserManager<NabuUser> manager, NabuUser user, string? password)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (string.IsNullOrEmpty(password))
        {
            // Identity's own validator says the password is too short.
            return Task.FromResult(IdentityResult.Success);
        }

        var context = GuessablePasswords.ContextWords(user.Email ?? user.UserName, user.DisplayName);
        return Task.FromResult(GuessablePasswords.Check(password, context, blockList.Contains) switch
        {
            PasswordWeakness.None => IdentityResult.Success,
            PasswordWeakness.Personal => IdentityResult.Failed(new IdentityError
            {
                Code = PersonalCode,
                Description = l["This password is too easy to guess: it is mostly your name, your email address or the name of this site."],
            }),
            _ => IdentityResult.Failed(new IdentityError
            {
                Code = GuessableCode,
                Description = l["This password is too easy to guess: it is a common password or a pattern such as 123456 or qwerty. Three or four random words make a strong password."],
            }),
        });
    }
}
