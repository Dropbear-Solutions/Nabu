using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Library;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Localization;
using Nabu.Web.Accounts;
using Nabu.Web.Endpoints;

namespace Nabu.Web.Guides;

/// <summary>
/// LIB-09 (ADR 0032): bulk action progress, pushed to the person who started the bulk action, on every page they have
/// open. A hub of its own beside <see cref="ExportHub"/>: the library page connects to it without knowing about exports.
/// Clients only listen; a page that cannot connect polls the bulk action's status instead. Messages go to one person,
/// so there is no workspace group to check; the connection closes when their sign-in ends (<see cref="LiveConnections"/>).
/// WP-1 (ADR 0084): its messages name no guide or page, only counts, what the person chose (folder, tag, person, format)
/// and a dated zip name; <c>BulkActionJob</c> checks each item through the permission service when it reaches it, and
/// the skipped items' titles are given only by the endpoint, which checks again.
/// </summary>
[Authorize]
internal sealed class BulkActionHub(LiveConnections connections) : NabuHub(connections)
{
    public const string Path = "/hubs/bulk-actions";

    /// <summary>The client method that receives a <see cref="BulkActionResponse"/> (without the skipped guides).</summary>
    public const string BulkActionUpdated = "bulkActionUpdated";
}

/// <summary>
/// Sends each change of a bulk action to the person who started it, in their language (L10N-01): the job runs outside
/// any request, so the person's profile culture is looked up, as <see cref="SignalRExportNotifier"/> does.
/// </summary>
internal sealed class SignalRBulkActionNotifier(
    IHubContext<BulkActionHub> hub,
    IServiceScopeFactory scopes,
    IStringLocalizer l,
    ILogger<SignalRBulkActionNotifier> logger) : IBulkActionNotifier
{
    public async Task BulkActionChangedAsync(BulkAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            string? culture;
            await using (var scope = scopes.CreateAsyncScope())
            {
                culture = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Users
                    .Where(u => u.Id == action.RequestedByUserId)
                    .Select(u => u.Culture)
                    .SingleOrDefaultAsync(cancellationToken);
            }

            BulkActionResponse response;
            using (CultureScope.For(culture))
            {
                // A zip that has just been made holds only guides the person could read a moment ago.
                response = BulkActionResponse.From(action, l, downloadable: action is { Status: BulkActionStatus.Completed, BlobKey: not null });
            }

            await hub.Clients.User(NabuUserIdProvider.Format(action.RequestedByUserId))
                .SendAsync(BulkActionHub.BulkActionUpdated, response, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Progress is a courtesy: pages poll when they miss it, so a failed push never fails the bulk action.
            logger.LogWarning(ex, "Progress of bulk action {BulkActionId} could not be pushed.", action.Id);
        }
    }
}
