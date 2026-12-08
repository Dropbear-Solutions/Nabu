namespace Nabu.Core.Events;

/// <summary>SEC-03 (ADR 0036): two-factor sign-in was turned on or off, or the recovery codes were replaced.</summary>
[EventName("user.two_factor_changed")]
public sealed record TwoFactorChanged(Guid UserId, string Change) : DomainEvent, IAuditedEvent
{
    public const string Enabled = "enabled";
    public const string AppChanged = "app_changed";
    public const string Disabled = "disabled";
    public const string RecoveryCodesReplaced = "recovery_codes_replaced";

    /// <summary>Turned off by the server's operator for someone who lost their phone and their recovery codes.</summary>
    public const string ResetByOperator = "reset_by_operator";

    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["change"] = Change };
}

/// <summary>SEC-03: someone signed in with one of their recovery codes; <see cref="Left"/> remain.</summary>
[EventName("user.recovery_code_used")]
public sealed record RecoveryCodeUsed(Guid UserId, int Left) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["left"] = Left.ToString(System.Globalization.CultureInfo.InvariantCulture) };
}
