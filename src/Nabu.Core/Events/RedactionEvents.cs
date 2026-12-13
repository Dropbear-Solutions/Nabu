using System.Globalization;

namespace Nabu.Core.Events;

/// <summary>
/// PRV-03 and PRV-07 (ADR 0042, ADR 0043): an Owner or Admin changed how the workspace redacts sensitive data. Audited
/// with the originals policy (<c>KeepForAdmins</c> or <c>KeepNone</c>) and the review days, before and after, and the
/// detectors that changed (<see cref="Detectors"/>): <c>automaticRedaction</c>, <c>emails</c>, <c>phones</c>,
/// <c>cardNumbers</c>, <c>ibans</c> and <c>apiKeys</c> with their new state, <c>on</c> or <c>off</c>, and
/// <c>nationalIdFormats</c> with the formats now on, separated by spaces, or <c>none</c>. When the workspace stopped
/// keeping originals, <see cref="OriginalsDeleted"/> says how many kept originals that deleted, at once and for good.
/// Never a rule's pattern: rules have events of their own.
/// </summary>
[EventName("workspace.redaction_settings_changed")]
public sealed record RedactionSettingsChanged(
    string PreviousOriginalsPolicy,
    string OriginalsPolicy,
    int PreviousReviewDays,
    int ReviewDays,
    IReadOnlyDictionary<string, string> Detectors,
    int OriginalsDeleted) : DomainEvent, IAuditedEvent
{
    public const string On = "on";
    public const string Off = "off";
    public const string NoFormats = "none";

    public AuditTarget AuditTarget => new("Workspace", WorkspaceId);

    public IReadOnlyDictionary<string, string> AuditDetails
    {
        get
        {
            var details = new Dictionary<string, string>(Detectors)
            {
                ["previousOriginalsPolicy"] = PreviousOriginalsPolicy,
                ["originalsPolicy"] = OriginalsPolicy,
                ["previousReviewDays"] = PreviousReviewDays.ToString(CultureInfo.InvariantCulture),
                ["reviewDays"] = ReviewDays.ToString(CultureInfo.InvariantCulture),
            };
            if (StoppedKeepingOriginals)
            {
                details["originalsDeleted"] = OriginalsDeleted.ToString(CultureInfo.InvariantCulture);
            }

            return details;
        }
    }

    /// <summary>The workspace stopped keeping originals with this change, so <see cref="OriginalsDeleted"/> applies.</summary>
    private bool StoppedKeepingOriginals =>
        OriginalsPolicy == nameof(Privacy.OriginalsPolicy.KeepNone) && PreviousOriginalsPolicy != OriginalsPolicy;
}

/// <summary>
/// PRV-05 (ADR 0042): an Owner or Admin added a redaction rule. <see cref="Kind"/> is <c>Pattern</c>,
/// <c>CssSelector</c>, <c>WindowName</c>, <c>ControlName</c> or a site; <see cref="Enabled"/> is <c>on</c> or
/// <c>off</c>. Audited with its name and kind, never its pattern, selector or window or control name.
/// </summary>
[EventName("redaction_rule.created")]
public sealed record RedactionRuleCreated(Guid RuleId, string Name, string Kind, string Enabled) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("RedactionRule", RuleId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["kind"] = Kind, ["enabled"] = Enabled };
}

/// <summary>
/// PRV-05 (ADR 0042): an Owner or Admin changed a redaction rule. <see cref="Fields"/> names what changed:
/// <c>name</c>, <c>value</c> (its pattern, selector or window name, which is never recorded) or <c>enabled</c>;
/// <see cref="Enabled"/> is whether it is now <c>on</c> or <c>off</c>.
/// </summary>
[EventName("redaction_rule.changed")]
public sealed record RedactionRuleChanged(Guid RuleId, string Name, string Kind, IReadOnlyList<string> Fields, string Enabled) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("RedactionRule", RuleId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["kind"] = Kind,
        ["fields"] = string.Join(' ', Fields),
        ["enabled"] = Enabled,
    };
}

/// <summary>PRV-05 (ADR 0042): an Owner or Admin deleted a redaction rule. Audited with its name and kind.</summary>
[EventName("redaction_rule.deleted")]
public sealed record RedactionRuleDeleted(Guid RuleId, string Name, string Kind) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("RedactionRule", RuleId, Name);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["kind"] = Kind };
}
