namespace Nabu.Infrastructure.Audit;

/// <summary>ADM-04 (ADR 0023): the <c>Audit</c> section.</summary>
public sealed class AuditOptions
{
    public const string SectionName = "Audit";

    /// <summary>
    /// Keep the audit log (default). False is for a testing environment only: nothing is audited, the audit database is
    /// neither checked nor used (<c>ConnectionStrings:Audit</c> may be empty), and the log reads as empty. The server
    /// refuses to start with it false in the Production environment.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// ADM-04 (ADR 0084): the slug of the workspace whose Owners also see the failed sign-ins that match no account (an
    /// address no account has, or someone a sign-in provider vouched for whom Nabu does not let in), and the honey traps
    /// (SEC-20). Such an attempt belongs to no workspace, so it goes to the people who run the server. Empty: the
    /// server's only workspace, when it has just one; with several, nobody, so that one organisation never sees another's
    /// visitors.
    /// </summary>
    public string? ServerWorkspace { get; set; }
}
