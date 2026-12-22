namespace Nabu.Core.Events;

/// <summary>How someone signed in or how an account came to be.</summary>
public static class SignInMethods
{
    public const string Password = "password";

    /// <summary>SEC-03: a password and a code from an authenticator app.</summary>
    public const string PasswordAndAuthenticator = "password+authenticator";

    /// <summary>SEC-03: a password and one of the account's recovery codes.</summary>
    public const string PasswordAndRecoveryCode = "password+recovery_code";
    public const string Microsoft = "microsoft";
    public const string Extension = "extension";
    public const string Setup = "setup";
    public const string Invitation = "invitation";
    public const string Registration = "registration";
}

/// <summary>ADM-04: a successful sign-in.</summary>
[EventName("user.signed_in")]
public sealed record UserSignedIn(Guid UserId, string Method) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["method"] = Method };
}

/// <summary>
/// ADM-04: a failed sign-in. <see cref="UserId"/> is set only when the address belongs to an account; the address
/// typed is never recorded (it may not be the person's, or a password typed in the wrong box, and recording it would
/// help account enumeration). <see cref="ProviderEmail"/> is the address a sign-in provider gave for an identity Nabu
/// refused (ADR 0084): nobody typed it, and it tells the people who run the server whom to invite. It is the entry's
/// personal data (the target's name), which erasure clears.
/// </summary>
[EventName("user.sign_in_failed")]
public sealed record UserSignInFailed(Guid? UserId, string Method, string Reason, string? ProviderEmail = null) : DomainEvent, IAuditedEvent
{
    public const string InvalidCredentials = "invalid_credentials";
    public const string LockedOut = "locked_out";
    public const string NotAllowed = "not_allowed";
    public const string Refused = "refused";

    /// <summary>USR-08: the account is deactivated (recorded only when the password was right).</summary>
    public const string Deactivated = "deactivated";

    /// <summary>SEC-20: a honey trap blocked the account (with a password, recorded only when it was right).</summary>
    public const string Blocked = "blocked";

    public AuditTarget AuditTarget => new("User", UserId, ProviderEmail);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["method"] = Method, ["reason"] = Reason };
}

[EventName("user.signed_out")]
public sealed record UserSignedOut(Guid UserId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);
}

/// <summary>A new account. <see cref="Source"/> is one of <see cref="SignInMethods"/>.</summary>
[EventName("user.created")]
public sealed record UserCreated(Guid UserId, string Email, string Source) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId, Email);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["source"] = Source };
}

[EventName("user.password_changed")]
public sealed record PasswordChanged(Guid UserId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);
}

[EventName("user.password_reset")]
public sealed record PasswordReset(Guid UserId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);
}

/// <summary>A sign-in provider (Microsoft) was linked to an account.</summary>
[EventName("user.login_linked")]
public sealed record ExternalLoginLinked(Guid UserId, string Provider) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["provider"] = Provider };
}

[EventName("user.login_unlinked")]
public sealed record ExternalLoginUnlinked(Guid UserId, string Provider) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["provider"] = Provider };
}

/// <summary>
/// ADM-09 (ADR 0044): a person's data was downloaded: by themselves, by an Owner or Admin of the only workspace they
/// belong to, or by the server's operator (<see cref="By"/>); the entry's actor is who downloaded it. Audited.
/// </summary>
[EventName("user.data_exported")]
public sealed record UserDataExported(Guid UserId, string By = UserDataExported.ByThemselves) : DomainEvent, IAuditedEvent
{
    public const string ByThemselves = "self";
    public const string ByWorkspaceAdmin = "workspace_admin";
    public const string ByOperator = "operator";

    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["by"] = By };
}

/// <summary>
/// ADM-09 (ADR 0044): a person's data was erased: by themselves, by an Owner of the workspace they were deactivated in,
/// or by the server's operator (<see cref="By"/>). Audited, with no name: the entry is about an ID.
/// </summary>
[EventName("user.erased")]
public sealed record UserErased(Guid UserId, string By) : DomainEvent, IAuditedEvent
{
    public const string ByThemselves = "self";
    public const string ByWorkspaceOwner = "workspace_owner";
    public const string ByOperator = "operator";

    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["by"] = By };
}
