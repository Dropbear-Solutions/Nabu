using System.Net;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Accounts;

namespace Nabu.IntegrationTests.Workspaces;

/// <summary>
/// SEC-12 and USR-08 (ADRs 0038 and 0035): a WebSocket to a hub is authenticated once, when it opens, so the server
/// closes it when the sign-in it was opened with ends: at once when an admin deactivates the person or signs them out,
/// and within a minute when the sign-in ends some other way. Other people's connections stay open.
/// </summary>
public sealed class LiveConnectionTests(DeactivationFixture app) : IClassFixture<DeactivationFixture>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Deactivating_someone_closes_their_open_hub_connections_at_once_SEC_12_USR_08()
    {
        var (hanId, han) = await app.Factory.SignedInMemberAsync(app.AcmeId, "han@example.com", WorkspaceRole.Editor);
        var (_, ida) = await app.Factory.SignedInMemberAsync(app.AcmeId, "ida@example.com", WorkspaceRole.Editor);
        using var hanBrowser = han;
        using var idaBrowser = ida;
        await using var exports = await ConnectAsync(han, "hubs/exports");
        await using var bell = await ConnectAsync(han, "hubs/notifications");
        await using var bulk = await ConnectAsync(han, "hubs/bulk-actions");
        await using var other = await ConnectAsync(ida, "hubs/notifications");

        (await app.Owner.DeactivateAsync(hanId, app.OwnerId)).StatusCode.Should().Be(HttpStatusCode.Redirect);

        await Task.WhenAll(Closed(exports), Closed(bell), Closed(bulk)).WaitAsync(Wait, Ct);
        other.State.Should().Be(HubConnectionState.Connected, "only the deactivated person's connections close");
    }

    [Fact]
    public async Task Signing_someone_out_closes_their_connections_and_the_sweep_closes_those_whose_sign_in_ended_elsewhere_SEC_12()
    {
        var (joId, jo) = await app.Factory.SignedInMemberAsync(app.AcmeId, "jo@example.com", WorkspaceRole.Editor);
        var (kaiId, kai) = await app.Factory.SignedInMemberAsync(app.AcmeId, "kai@example.com", WorkspaceRole.Viewer);
        using var joBrowser = jo;
        using var kaiBrowser = kai;
        await using var jos = await ConnectAsync(jo, "hubs/notifications");
        await using var kais = await ConnectAsync(kai, "hubs/notifications");
        await using var owners = await ConnectAsync(app.Owner, "hubs/notifications");

        // An admin signs Jo out of every browser: Jo's connection closes at once.
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<MemberDeactivationService>().SignOutAsync(app.AcmeId, app.OwnerId, joId, Ct)).Succeeded.Should().BeTrue();
        }

        await Closed(jos).WaitAsync(Wait, Ct);

        // Kai's session ends without the web app being told (as when the operator signs someone out from the command
        // line): the next sweep closes Kai's connection, and only Kai's.
        await GuideData.ExecuteAsync(app.Factory, db => db.UserSessions.Where(s => s.UserId == kaiId).ExecuteDeleteAsync(Ct));
        kais.State.Should().Be(HubConnectionState.Connected);
        var live = app.Factory.Services.GetRequiredService<LiveConnections>();
        await live.SweepAsync(Ct);
        await Closed(kais).WaitAsync(Wait, Ct);
        owners.State.Should().Be(HubConnectionState.Connected);
        (await live.SweepAsync(Ct)).Should().Be(0, "nothing else has ended");
    }

    /// <summary>A hub connection over a WebSocket, with the browser's sign-in cookie, as a browser opens it.</summary>
    private async Task<HubConnection> ConnectAsync(TestBrowser browser, string path)
    {
        var cookies = browser.Cookies.GetCookieHeader(TestBrowser.BaseAddress);
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(TestBrowser.BaseAddress, path), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.HttpMessageHandlerFactory = _ => app.Factory.Server.CreateHandler();
                options.Headers["Cookie"] = cookies;
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = app.Factory.Server.CreateWebSocketClient();
                    client.ConfigureRequest = request => request.Headers.Cookie = cookies;
                    return await client.ConnectAsync(context.Uri, cancellationToken);
                };
            })
            .Build();
        await connection.StartAsync(Ct);
        connection.State.Should().Be(HubConnectionState.Connected);
        return connection;
    }

    /// <summary>Completes when the server closes the connection.</summary>
    private static Task Closed(HubConnection connection)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        if (connection.State == HubConnectionState.Disconnected)
        {
            closed.TrySetResult();
        }

        return closed.Task;
    }
}
