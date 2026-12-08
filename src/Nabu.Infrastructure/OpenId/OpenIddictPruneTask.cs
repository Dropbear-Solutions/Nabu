using Nabu.Core.Jobs;
using OpenIddict.Abstractions;

namespace Nabu.Infrastructure.OpenId;

/// <summary>
/// SEC-09: deletes extension sign-in tokens and authorizations that expired or were revoked more than two weeks ago,
/// so the OpenIddict tables do not grow without bound.
/// </summary>
internal sealed class OpenIddictPruneTask(
    IOpenIddictTokenManager tokens,
    IOpenIddictAuthorizationManager authorizations,
    TimeProvider time) : IMaintenanceTask
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(14);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var threshold = time.GetUtcNow() - KeepFor;
        await tokens.PruneAsync(threshold, cancellationToken);
        await authorizations.PruneAsync(threshold, cancellationToken);
    }
}
