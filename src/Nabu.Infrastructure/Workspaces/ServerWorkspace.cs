using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Audit;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Workspaces;

/// <summary>
/// ADM-04 and SEC-20 (ADRs 0084 and 0091): the workspace of the people who run the server. What belongs to no workspace,
/// a stranger's failed sign-in or a honey trap, is for its Owners: the one <see cref="AuditOptions.ServerWorkspace"/> names,
/// or else the server's only workspace. On a server with several workspaces and none named there is none: one
/// organisation never learns who knocked at another's door.
/// </summary>
public sealed class ServerWorkspace(NabuDbContext db, IOptions<AuditOptions> options)
{
    /// <summary>Its ID and its name in addresses (<c>/w/{slug}</c>), or null when there is none.</summary>
    public async Task<(Guid Id, string? Slug)?> FindAsync(CancellationToken cancellationToken)
    {
        var workspaces = db.Workspaces.AsNoTracking();
        if (options.Value.ServerWorkspace is { } named && !string.IsNullOrWhiteSpace(named))
        {
            var slug = named.Trim().ToLowerInvariant();
            workspaces = workspaces.Where(w => w.Slug == slug);
        }

        var found = await workspaces.OrderBy(w => w.Id).Select(w => new { w.Id, w.Slug }).Take(2).ToListAsync(cancellationToken);
        return found.Count == 1 ? (found[0].Id, found[0].Slug) : null;
    }

    /// <summary>Whether someone with <paramref name="role"/> in the workspace is one of the people who run the server.</summary>
    public async Task<bool> IsOwnerAsync(Guid workspaceId, WorkspaceRole role, CancellationToken cancellationToken) =>
        role == WorkspaceRole.Owner && (await FindAsync(cancellationToken))?.Id == workspaceId;
}
