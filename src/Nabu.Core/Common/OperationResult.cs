namespace Nabu.Core.Common;

/// <summary>Outcome of a command that can be refused for a reason the user should see.</summary>
public readonly record struct OperationResult(bool Succeeded, string? Error)
{
    public static OperationResult Ok { get; } = new(true, null);

    public static OperationResult Fail(string error) => new(false, error);
}

/// <summary>Outcome of a command that returns a value when it succeeds.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory methods read naturally at call sites: OperationResult<Guid>.Ok(id).")]
public readonly record struct OperationResult<T>(bool Succeeded, T? Value, string? Error)
{
    public static OperationResult<T> Ok(T value) => new(true, value, null);

    public static OperationResult<T> Fail(string error) => new(false, default, error);
}
