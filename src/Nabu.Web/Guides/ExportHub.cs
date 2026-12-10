using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Nabu.Core.Guides;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Permissions;
using Nabu.Web.Accounts;
using Nabu.Web.Endpoints;

namespace Nabu.Web.Guides;

/// <summary>
/// EXP-01, EXP-02 and EXP-09: export progress, pushed to the person who asked for the export. This is the only use
/// of SignalR in v0.1. Clients only listen; the page falls back to polling the export's status if it cannot connect.
/// Like every hub it has no groups and no methods to call: messages go to one person, about what they asked for, so
/// there is no workspace to check. The connection closes when the person's sign-in ends (<see cref="LiveConnections"/>).
/// </summary>
[Authorize]
internal sealed class ExportHub(LiveConnections connections) : NabuHub(connections)
{
    public const string Path = "/hubs/exports";

    /// <summary>The client method that receives an <see cref="ExportResponse"/>.</summary>
    public const string ExportUpdated = "exportUpdated";
}

/// <summary>
/// Sends each change of an export to every open page of the person who asked for it, in their language (L10N-01): the
/// export job runs outside any request, so the person's profile culture is looked up. WP-1 (ADR 0084): the person's
/// access to the guide or page is checked again through <see cref="IPermissionService"/> before each message, as the
/// export endpoints check it on every poll. Someone who lost it meanwhile (unshared, removed, the item deleted) is told
/// only that the export failed, without its file name, which carries the item's title, or its download address.
/// </summary>
internal sealed class SignalRExportNotifier(
    IHubContext<ExportHub> hub,
    IServiceScopeFactory scopes,
    IStringLocalizer l,
    ILogger<SignalRExportNotifier> logger) : IExportNotifier
{
    public async Task ExportChangedAsync(ExportFile export, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(export);
        try
        {
            string? culture;
            bool canOpen;
            await using (var scope = scopes.CreateAsyncScope())
            {
                culture = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Users
                    .Where(u => u.Id == export.RequestedByUserId)
                    .Select(u => u.Culture)
                    .SingleOrDefaultAsync(cancellationToken);
                var permissions = scope.ServiceProvider.GetRequiredService<IPermissionService>();
                canOpen = export.Item.Type == ItemType.Page
                    ? await permissions.FindPageAsync(export.Item.Id, export.RequestedByUserId, cancellationToken) is not null
                    : await permissions.FindGuideAsync(export.Item.Id, export.RequestedByUserId, cancellationToken) is not null;
            }

            ExportResponse response;
            using (CultureScope.For(culture))
            {
                response = canOpen ? ExportResponse.From(export, l) : ExportResponse.Withheld(export, l);
            }

            await hub.Clients.User(NabuUserIdProvider.Format(export.RequestedByUserId))
                .SendAsync(ExportHub.ExportUpdated, response, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Progress is a courtesy: pages poll when they miss it, so a failed push never fails the export.
            logger.LogWarning(ex, "Progress of export {ExportId} could not be pushed.", export.Id);
        }
    }
}

/// <summary>SignalR addresses people by their Nabu user ID, whichever way they signed in.</summary>
internal sealed class NabuUserIdProvider : IUserIdProvider
{
    public static string Format(Guid userId) => userId.ToString("N");

    public string? GetUserId(HubConnectionContext connection) =>
        connection?.User.FindUserId() is { } id ? Format(id) : null;
}
