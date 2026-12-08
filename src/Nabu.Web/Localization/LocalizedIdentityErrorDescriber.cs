using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Localization;

namespace Nabu.Web.Localization;

/// <summary>
/// L10N-01: ASP.NET Identity's error messages (a password that breaks a rule, a duplicate email address), from the
/// shared resource so they are translated like every other message.
/// </summary>
public sealed class LocalizedIdentityErrorDescriber(IStringLocalizer<SharedResource> l) : IdentityErrorDescriber
{
    public override IdentityError DefaultError() => Error(nameof(DefaultError), l["Something went wrong. Try again."]);

    public override IdentityError ConcurrencyFailure() => Error(nameof(ConcurrencyFailure), l["Someone else changed this account in the meantime. Try again."]);

    public override IdentityError PasswordMismatch() => Error(nameof(PasswordMismatch), l["The password is incorrect."]);

    public override IdentityError InvalidToken() => Error(nameof(InvalidToken), l["This link has expired or is not valid. Ask for a new one."]);

    public override IdentityError RecoveryCodeRedemptionFailed() => Error(nameof(RecoveryCodeRedemptionFailed), l["That recovery code is not valid."]);

    public override IdentityError LoginAlreadyAssociated() => Error(nameof(LoginAlreadyAssociated), l["This sign-in is already linked to another account."]);

    public override IdentityError InvalidUserName(string? userName) => Error(nameof(InvalidUserName), l["Enter a valid email address."]);

    public override IdentityError InvalidEmail(string? email) => Error(nameof(InvalidEmail), l["Enter a valid email address."]);

    public override IdentityError DuplicateUserName(string userName) => Error(nameof(DuplicateUserName), l["An account with this email address already exists."]);

    public override IdentityError DuplicateEmail(string email) => Error(nameof(DuplicateEmail), l["An account with this email address already exists."]);

    public override IdentityError InvalidRoleName(string? role) => Error(nameof(InvalidRoleName), l["That role name is not valid."]);

    public override IdentityError DuplicateRoleName(string role) => Error(nameof(DuplicateRoleName), l["That role already exists."]);

    public override IdentityError UserAlreadyHasPassword() => Error(nameof(UserAlreadyHasPassword), l["This account already has a password."]);

    public override IdentityError UserLockoutNotEnabled() => Error(nameof(UserLockoutNotEnabled), l["Lockout is not enabled for this account."]);

    public override IdentityError UserAlreadyInRole(string role) => Error(nameof(UserAlreadyInRole), l["This account already has that role."]);

    public override IdentityError UserNotInRole(string role) => Error(nameof(UserNotInRole), l["This account does not have that role."]);

    public override IdentityError PasswordTooShort(int length) => Error(nameof(PasswordTooShort), l["Use at least {0} characters.", length]);

    public override IdentityError PasswordRequiresUniqueChars(int uniqueChars) => Error(nameof(PasswordRequiresUniqueChars), l["Use at least {0} different characters.", uniqueChars]);

    public override IdentityError PasswordRequiresNonAlphanumeric() => Error(nameof(PasswordRequiresNonAlphanumeric), l["Add a symbol, such as ! or #."]);

    public override IdentityError PasswordRequiresDigit() => Error(nameof(PasswordRequiresDigit), l["Add a number (0–9)."]);

    public override IdentityError PasswordRequiresLower() => Error(nameof(PasswordRequiresLower), l["Add a lowercase letter (a–z)."]);

    public override IdentityError PasswordRequiresUpper() => Error(nameof(PasswordRequiresUpper), l["Add an uppercase letter (A–Z)."]);

    private static IdentityError Error(string code, string description) => new() { Code = code, Description = description };
}
