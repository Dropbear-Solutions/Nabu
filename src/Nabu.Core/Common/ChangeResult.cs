namespace Nabu.Core.Common;

public enum ChangeStatus
{
    Saved,

    /// <summary>The input was refused; <see cref="ChangeResult.Error"/> says why.</summary>
    Invalid,

    /// <summary>EDT-05: someone else saved first (optimistic concurrency); reload and try again.</summary>
    Conflict,
}

/// <summary>Outcome of an edit that uses optimistic concurrency.</summary>
public readonly record struct ChangeResult(ChangeStatus Status, string? Error = null, byte[]? RowVersion = null)
{
    public static ChangeResult Saved(byte[] rowVersion) => new(ChangeStatus.Saved, null, rowVersion);

    public static ChangeResult Invalid(string error) => new(ChangeStatus.Invalid, error);

    public static ChangeResult Conflict { get; } = new(ChangeStatus.Conflict);
}
