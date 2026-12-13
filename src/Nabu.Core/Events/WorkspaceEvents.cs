namespace Nabu.Core.Events;

[EventName("workspace.created")]
public sealed record WorkspaceCreated(string Name) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Workspace", WorkspaceId, Name);
}

/// <summary>ADM-04: settings changed. <see cref="Changes"/> holds the new value of each setting that changed.</summary>
[EventName("workspace.settings_changed")]
public sealed record WorkspaceSettingsChanged(IReadOnlyDictionary<string, string> Changes) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Workspace", WorkspaceId);

    public IReadOnlyDictionary<string, string> AuditDetails => Changes;
}

/// <summary>An invitation by email (USR-04). The address is personal data, so it is the target's name only.</summary>
[EventName("member.invited")]
public sealed record MemberInvited(Guid InvitationId, string Email, string Role) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Invitation", InvitationId, Email);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["role"] = Role };
}

[EventName("invitation.revoked")]
public sealed record InvitationRevoked(Guid InvitationId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Invitation", InvitationId);
}

/// <summary>Someone joined a workspace: through an invitation, automatically from Microsoft, or by creating it.</summary>
[EventName("member.joined")]
public sealed record MemberJoined(Guid UserId, string Role, string Via) : DomainEvent, IAuditedEvent
{
    public const string ViaInvitation = "invitation";
    public const string ViaMicrosoft = "microsoft";
    public const string ViaCreation = "creation";

    /// <summary>EXP-08 (ADR 0051): made a member by importing a workspace file, as they were in the workspace exported.</summary>
    public const string ViaImport = "import";

    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["role"] = Role, ["via"] = Via };
}

[EventName("member.role_changed")]
public sealed record MemberRoleChanged(Guid UserId, string PreviousRole, string Role) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["previousRole"] = PreviousRole, ["role"] = Role };
}

[EventName("member.removed")]
public sealed record MemberRemoved(Guid UserId, string PreviousRole) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["previousRole"] = PreviousRole };
}

/// <summary>
/// USR-08 (ADR 0035): a member was deactivated in a workspace and their content given to <see cref="ReceiverUserId"/>:
/// the reassignment's log. <see cref="Reassigned"/> says what went to the receiver and what ended, as counts (strings, as
/// every audit detail is): <c>guides</c>, <c>folders</c> (of their personal space, moved with it as
/// <c>personalSpaceId</c>), <c>grantsTransferred</c>, <c>grantsRemoved</c>, <c>teamsLeft</c>, <c>recordings</c>,
/// <c>invitationsWithdrawn</c>, <c>tokensRevoked</c> (their personal access tokens limited to the workspace, or all of
/// them with the account, SEC-08), and <c>account</c>: <c>deactivated</c> when this was their last workspace, otherwise
/// <c>active</c>. Withdrawn invitations and stopped bulk actions also have their own events.
/// </summary>
[EventName("member.deactivated")]
public sealed record MemberDeactivated(Guid UserId, string Role, Guid ReceiverUserId, IReadOnlyDictionary<string, string> Reassigned) : DomainEvent, IAuditedEvent
{
    public const string AccountDeactivated = "deactivated";
    public const string AccountActive = "active";

    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>(Reassigned)
    {
        ["role"] = Role,
        ["receiverUserId"] = ReceiverUserId.ToString(),
    };
}

/// <summary>
/// USR-08 (ADR 0035): a deactivated member got their membership back, with the role they had. <see cref="Account"/> is
/// <c>reactivated</c> when their account had been deactivated with it, otherwise <c>active</c>. Their content stays with
/// whoever received it.
/// </summary>
[EventName("member.reactivated")]
public sealed record MemberReactivated(Guid UserId, string Role, string Account) : DomainEvent, IAuditedEvent
{
    public const string AccountReactivated = "reactivated";

    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string> { ["role"] = Role, ["account"] = Account };
}

/// <summary>
/// SEC-12 (ADR 0075): an Owner or Admin signed a member out of every browser and browser extension, without
/// deactivating them. <see cref="Sessions"/> is how many browser sessions ended. Their account and membership are
/// unchanged: they can sign in again at once.
/// </summary>
[EventName("member.signed_out")]
public sealed record MemberSignedOut(Guid UserId, string Role, int Sessions) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("User", UserId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["role"] = Role,
        ["sessions"] = Sessions.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// ADM-04 (ADR 0044): an Owner or Admin downloaded the workspace's audit log as CSV. Audited, so who copied the log
/// out is in the log too. The details are the filter's category, action and dates, never a person.
/// </summary>
[EventName("audit.exported")]
public sealed record AuditLogExported(string Category, string? From, string? To, string? Action = null) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Workspace", WorkspaceId);

    public IReadOnlyDictionary<string, string> AuditDetails
    {
        get
        {
            var details = new Dictionary<string, string> { ["category"] = Category };
            if (From is not null)
            {
                details["from"] = From;
            }

            if (To is not null)
            {
                details["to"] = To;
            }

            if (Action is not null)
            {
                details["action"] = Action;
            }

            return details;
        }
    }
}

/// <summary>
/// EXP-08 (ADR 0051): the workspace was written to a workspace file (by the server's operator, so there is no actor).
/// The file holds everything in the workspace, unredacted originals included, so writing one is audited.
/// </summary>
[EventName("export.workspace")]
public sealed record WorkspaceExported(int Guides, int Files) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Workspace", WorkspaceId);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["guides"] = Guides.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["files"] = Files.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// EXP-08 (ADR 0051): a workspace file was imported into this workspace (a new one, or into <see cref="FolderId"/> of an
/// existing one). <see cref="PeopleNotFound"/> counts the people of the file with no account (or, for an existing
/// workspace, no membership) here, whose guides went to the importing person.
/// </summary>
[EventName("import.workspace")]
public sealed record WorkspaceImported(string Source, int Guides, int PeopleNotFound, Guid? FolderId) : DomainEvent, IAuditedEvent
{
    public AuditTarget AuditTarget => new("Workspace", WorkspaceId, Source);

    public IReadOnlyDictionary<string, string> AuditDetails => new Dictionary<string, string>
    {
        ["guides"] = Guides.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["peopleNotFound"] = PeopleNotFound.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
