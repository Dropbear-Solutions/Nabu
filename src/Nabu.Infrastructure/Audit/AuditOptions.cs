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
}
