namespace Nabu.Infrastructure.Identity;

/// <summary>
/// SEC-12 and USR-08 (ADRs 0038 and 0035): told, once the change is saved, that some of a person's sign-ins have ended:
/// sessions deleted, or the account deactivated or erased. A request made with an ended sign-in is refused at once; a
/// connection that outlives its request (the SignalR hubs, over WebSockets) is closed by the web app's implementation.
/// </summary>
public interface ISignInsEnded
{
    Task EndedAsync(Guid userId, CancellationToken cancellationToken);
}

/// <summary>Where no connection outlives its request (the command line, tests of services): nothing to close.</summary>
internal sealed class NullSignInsEnded : ISignInsEnded
{
    public Task EndedAsync(Guid userId, CancellationToken cancellationToken) => Task.CompletedTask;
}
