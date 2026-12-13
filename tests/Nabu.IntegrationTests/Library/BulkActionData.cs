using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nabu.Core.Library;
using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Library;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.Web.Guides;

namespace Nabu.IntegrationTests.Library;

/// <summary>A bulk action as the API returns it (LIB-09).</summary>
public sealed record BulkActionDto(
    Guid Id,
    string Action,
    string Status,
    int Total,
    int Processed,
    int Done,
    int Skipped,
    Guid? FolderId,
    string? Tag,
    Guid? UserId,
    string? Permission,
    string? Format,
    string? FailureReason,
    string? FileName,
    string? DownloadUrl,
    DateTime CreatedUtc,
    DateTime? CompletedUtc,
    DateTime? ExpiresUtc,
    IReadOnlyList<SkippedGuideDto>? SkippedGuides,
    Guid? TeamId = null,
    string? Level = null);

public sealed record SkippedGuideDto(Guid GuideId, string? Title, string Reason);

/// <summary>What one progress message said.</summary>
public sealed record BulkSnapshot(Guid Id, BulkActionStatus Status, int Position, int Done, int Skipped);

/// <summary>Every bulk action progress message sent while a test runs, and a hook to act when one is sent.</summary>
public sealed class BulkNotifications
{
    private readonly ConcurrentQueue<BulkSnapshot> _sent = new();

    /// <summary>Called after each message is sent, inside the job: a test stops the job, or changes data, here.</summary>
    public Func<BulkAction, Task>? OnSent { get; set; }

    public IReadOnlyList<BulkSnapshot> For(Guid bulkActionId) => [.. _sent.Where(s => s.Id == bulkActionId)];

    internal async Task SentAsync(BulkAction action)
    {
        _sent.Enqueue(new BulkSnapshot(action.Id, action.Status, action.Position, action.Done, action.Skipped));
        if (OnSent is { } hook)
        {
            await hook(action);
        }
    }
}

/// <summary>Passes every message on to SignalR, as the real server does, and records it.</summary>
internal sealed class RecordingBulkActionNotifier(SignalRBulkActionNotifier signalR, BulkNotifications notifications) : IBulkActionNotifier
{
    public async Task BulkActionChangedAsync(BulkAction action, CancellationToken cancellationToken)
    {
        await signalR.BulkActionChangedAsync(action, cancellationToken);
        await notifications.SentAsync(action);
    }
}

/// <summary>
/// LIB-09: workspace Acme: Olive (Owner), Ed and Eve (Editors), Vic (Viewer); the open folder Finance and the Restricted
/// folder Board, which only Olive can see. Workspace Globex: Mallory (Owner), who must never reach anything in Acme.
/// Everyone is signed in with a browser; progress messages are recorded in <see cref="Notifications"/>.
/// </summary>
public sealed class BulkActionFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Olive = "owner@example.com";
    public const string Ed = "ed@example.com";
    public const string Eve = "eve@example.com";
    public const string Vic = "vic@example.com";
    public const string Mallory = "mallory@globex.example";

    private readonly Dictionary<string, TestBrowser> _browsers = [];
    private readonly Dictionary<string, string> _tokens = [];
    private Guid? _exportOfEd;

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public BulkNotifications Notifications { get; } = new();

    public Guid Acme { get; private set; }

    public Guid OliveId { get; private set; }

    public Guid EdId { get; private set; }

    public Guid EveId { get; private set; }

    public Guid VicId { get; private set; }

    public Folder Finance { get; private set; } = null!;

    public Folder Board { get; private set; } = null!;

    public TestBrowser Browser(string email) => _browsers[email];

    /// <summary>A finished Markdown bulk export Ed started, of a guide everyone in Acme can read; made on first use.</summary>
    public async Task<Guid> ExportOfEdAsync()
    {
        if (_exportOfEd is null)
        {
            var guide = await Factory.CreateGuideAsync(Ed, "Readable by everyone", Finance.Id);
            var result = await Browser(Ed).RunBulkAsync(Factory, new { action = "export", guideIds = new[] { guide.Id }, format = "Markdown" });
            result.DownloadUrl.Should().NotBeNull(result.FailureReason);
            _exportOfEd = result.Id;
        }

        return _exportOfEd.Value;
    }

    /// <summary>A bearer client for a person, as the extension or an API client would call (fresh client each time).</summary>
    public async Task<HttpClient> BearerAsync(string email)
    {
        if (!_tokens.TryGetValue(email, out var token))
        {
            token = await Factory.AccessTokenAsync(Browser(email));
            _tokens[email] = token;
        }

        return Factory.BearerClient(token);
    }

    public async ValueTask InitializeAsync()
    {
        Factory.AllowExtension();
        Factory.Settings["RateLimiting:BulkActionPermitLimit"] = "100000";
        Factory.ServiceOverrides.Add(services =>
        {
            services.AddSingleton<SignalRBulkActionNotifier>();
            services.Replace(ServiceDescriptor.Singleton<IBulkActionNotifier>(provider =>
                new RecordingBulkActionNotifier(provider.GetRequiredService<SignalRBulkActionNotifier>(), Notifications)));
        });

        OliveId = await Factory.CreateOwnerOfNewWorkspaceAsync(Olive, "Acme");
        Acme = await Factory.WorkspaceIdAsync("Acme");
        EdId = await Factory.AddMemberAsync(Acme, Ed, WorkspaceRole.Editor);
        EveId = await Factory.AddMemberAsync(Acme, Eve, WorkspaceRole.Editor);
        VicId = await Factory.AddMemberAsync(Acme, Vic, WorkspaceRole.Viewer);
        await Factory.CreateOwnerOfNewWorkspaceAsync(Mallory, "Globex");
        Finance = await Factory.CreateFolderAsync(Acme, OliveId, "Finance");
        Board = await Factory.CreateFolderAsync(Acme, OliveId, "Board", restricted: true);
        foreach (var email in new[] { Olive, Ed, Eve, Vic, Mallory })
        {
            var browser = new TestBrowser(Factory);
            (await browser.SignInAsync(email)).StatusCode.Should().Be(HttpStatusCode.Redirect);
            _browsers[email] = browser;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
        {
            browser.Dispose();
        }

        await Factory.DisposeAsync();
    }
}

/// <summary>Starts bulk actions through the API, runs their jobs and reads their reports.</summary>
public static class BulkActions
{
    public const string Path = "/api/v1/bulk-actions";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string StatusPath(Guid id) => $"{Path}/{id}";

    /// <summary>Starts a bulk action with the browser's cookies, as the library page will.</summary>
    public static Task<HttpResponseMessage> StartBulkAsync(this TestBrowser browser, object body) =>
        browser.SendJsonAsync(HttpMethod.Post, Path, body);

    /// <summary>Starts a bulk action, checks it was queued, and returns it.</summary>
    public static async Task<BulkActionDto> QueueBulkAsync(this TestBrowser browser, object body)
    {
        var accepted = await browser.StartBulkAsync(body);
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync(Ct));
        var queued = (await accepted.Content.ReadFromJsonAsync<BulkActionDto>(Ct))!;
        queued.Status.Should().Be("Queued");
        queued.Processed.Should().Be(0);
        accepted.Headers.Location!.OriginalString.Should().Be(StatusPath(queued.Id));
        return queued;
    }

    /// <summary>Starts a bulk action, runs every job until none is due, and returns its final status and report.</summary>
    public static async Task<BulkActionDto> RunBulkAsync(this TestBrowser browser, NabuAppFactory factory, object body)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var queued = await browser.QueueBulkAsync(body);
        await factory.RunJobsAsync();
        return await browser.BulkStatusAsync(queued.Id);
    }

    public static async Task<BulkActionDto> BulkStatusAsync(this TestBrowser browser, Guid id)
    {
        ArgumentNullException.ThrowIfNull(browser);
        var response = await browser.GetAsync(StatusPath(id));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<BulkActionDto>(Ct))!;
    }

    public static Task<BulkAction> BulkRowAsync(this NabuAppFactory factory, Guid id) =>
        GuideData.QueryAsync(factory, db => db.BulkActions.AsNoTracking().SingleAsync(a => a.Id == id, Ct));

    /// <summary>The tags of a guide, by name.</summary>
    public static Task<List<string>> TagsOfAsync(this NabuAppFactory factory, Guid guideId) =>
        GuideData.QueryAsync(factory, db => (from it in db.ItemTags
                                             join t in db.Tags on it.TagId equals t.Id
                                             where it.ItemType == ItemType.Guide && it.ItemId == guideId
                                             select t.Name).ToListAsync(Ct));

    /// <summary>A SignalR connection to the bulk action hub with the browser's cookies, over long polling.</summary>
    public static HubConnection Hub(NabuAppFactory factory, TestBrowser browser)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(browser);
        return new HubConnectionBuilder()
            .WithUrl(new Uri(TestBrowser.BaseAddress, "hubs/bulk-actions"), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                var cookies = browser.Cookies.GetCookieHeader(TestBrowser.BaseAddress);
                if (cookies.Length > 0)
                {
                    options.Headers["Cookie"] = cookies;
                }
            })
            .AddJsonProtocol(options => options.PayloadSerializerOptions.PropertyNameCaseInsensitive = true)
            .Build();
    }
}
