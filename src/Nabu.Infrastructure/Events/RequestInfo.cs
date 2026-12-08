namespace Nabu.Infrastructure.Events;

/// <summary>Who is making the current request and from where, for the events it raises (ADM-04).</summary>
public interface IRequestInfo
{
    Guid? UserId { get; }

    string? ClientIp { get; }

    string? UserAgent { get; }
}

/// <summary>No request: background jobs and tests.</summary>
internal sealed class NoRequestInfo : IRequestInfo
{
    public Guid? UserId => null;

    public string? ClientIp => null;

    public string? UserAgent => null;
}
