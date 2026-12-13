using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Infrastructure.Ai;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Ai;

/// <summary>AI as shipped: off for the server (<c>AI:Enabled</c> false), with <see cref="FakeAi"/> standing by.</summary>
public sealed class AiOffFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public FakeAi Ai { get; } = new();

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString());

    public TestBrowser Owner { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Factory.ServiceOverrides.Add(services => services.AddSingleton<IAiClientFactory>(Ai));
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory, "olive@off.example", "Quiet");
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>
/// WP-13 (ADR 0062): "With AI turned off, Nabu works exactly as before and makes no AI calls at all." No control, page,
/// link or endpoint of AI exists, and no AI client is ever made.
/// </summary>
public sealed class AiOffTests(AiOffFixture app) : IClassFixture<AiOffFixture>
{
    [Fact]
    public async Task With_AI_off_for_the_server_there_are_no_AI_controls_and_no_AI_calls()
    {
        var guideId = await app.Factory.CreateTextGuideAsync("olive@off.example", "Quiet guide", steps: ["click a"]);

        var editor = await app.Owner.OpenAsync($"/guides/{guideId}/edit");
        editor.QuerySelector("#open-ai").Should().BeNull();
        editor.QuerySelector("#ai-panel").Should().BeNull();
        editor.QuerySelectorAll("script[src*='ai-suggestions']").Should().BeEmpty();
        editor.QuerySelectorAll("a[href$='/ai']").Should().BeEmpty("the admin menu has no AI page");
        var library = await app.Owner.OpenAsync("/");
        library.QuerySelector("#ai-document-open").Should().BeNull("AI-06: no document is offered");
        library.QuerySelector("#ai-document-dialog").Should().BeNull();
        library.QuerySelectorAll("script[src*='/js/pages/ai-document.']").Should().BeEmpty();

        foreach (var (method, url) in new[]
        {
            (HttpMethod.Get, $"/api/v1/guides/{guideId}/ai/suggestions"),
            (HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions"),
            (HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/{Guid.NewGuid()}/accept"),
            (HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/reject-all"),
        })
        {
            (await app.Owner.SendJsonAsync(method, url, method == HttpMethod.Post ? new { kind = "StepText" } : null)).StatusCode.Should().Be(HttpStatusCode.NotFound, $"{method} {url}");
        }

        // AI-06: no document is made from guides either.
        (await app.Owner.SendJsonAsync(HttpMethod.Post, "/api/v1/ai/documents", new { guideIds = new[] { guideId }, template = "sop" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "POST /api/v1/ai/documents");

        (await app.Owner.GetAsync("/w/quiet/ai")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        app.Ai.ClientsMade.Should().Be(0, "with AI off, Nabu makes no AI calls at all");
        app.Ai.Requests.Should().BeEmpty();
    }
}

/// <summary>
/// WP-13 acceptance 3, "no AI calls (checked at the network level)": a server with a provider configured but AI off
/// (<c>AI:Enabled</c> false) and the real <see cref="IAiClientFactory"/> records a guide whose control has no name (the
/// case AI-04 would ask a vision model about), opens the editor and library, asks every AI endpoint and runs every
/// job, and the provider's address never sees a single connection.
/// </summary>
public sealed class AiOffNetworkTests(SqlServerFixture sql) : IAsyncLifetime
{
    private readonly ConnectionCounter _provider = ConnectionCounter.Start();
    private NabuAppFactory _factory = null!;
    private TestBrowser _owner = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = new NabuAppFactory(sql.NewDatabaseConnectionString());
        _factory.AllowExtension();
        _factory.Settings["AI:Enabled"] = "false";
        _factory.Settings["AI:Default:Provider"] = "OpenAiCompatible";
        _factory.Settings["AI:Default:Endpoint"] = $"http://127.0.0.1:{_provider.Port}/v1";
        _factory.Settings["AI:Default:Model"] = "any-model";
        _factory.Settings["AI:Default:VisionModel"] = "any-vision-model";
        _factory.Settings["AI:AllowedPrivateHosts:0"] = "127.0.0.1";
        _owner = new TestBrowser(_factory);
        await _owner.SetupOwnerAsync(_factory, "olive@wire.example", "Wire");
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _factory.DisposeAsync();
        _provider.Dispose();
    }

    [Fact]
    public async Task With_AI_off_nothing_connects_to_the_configured_provider()
    {
        using var api = _factory.BearerClient(await _factory.AccessTokenAsync(_owner));
        var recording = await Recordings.Recorder.RecordGuideAsync(_factory, api, Recordings.Recorder.Navigate(1), Recordings.Recorder.Click(2, string.Empty, "#mystery"));
        recording.GuideId.Should().NotBeNull(recording.FailureReason);
        var guideId = recording.GuideId!.Value;

        (await _owner.OpenAsync($"/guides/{guideId}/edit")).QuerySelector("#open-ai").Should().BeNull();
        (await _owner.OpenAsync("/")).QuerySelector("#ai-document-open").Should().BeNull();
        foreach (var kind in new[] { "StepText", "Overview", "Tips", "ControlLabels" })
        {
            (await _owner.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions", new { kind })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        (await _owner.SendJsonAsync(HttpMethod.Post, "/api/v1/ai/documents", new { guideIds = new[] { guideId }, template = "sop" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await _factory.RunJobsAsync();

        _provider.Connections.Should().Be(0, "with AI off, Nabu opens no connection to the AI provider");

        // The counter does count: one connection made here by hand.
        using (var probe = new System.Net.Sockets.TcpClient())
        {
            await probe.ConnectAsync(IPAddress.Loopback, _provider.Port, TestContext.Current.CancellationToken);
        }

        await _provider.WaitForAsync(1);
        _provider.Connections.Should().Be(1);
    }
}

/// <summary>A TCP listener on the loopback address that counts the connections made to it and answers none.</summary>
internal sealed class ConnectionCounter : IDisposable
{
    private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private int _connections;

    private ConnectionCounter()
    {
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Connections => Volatile.Read(ref _connections);

    public static ConnectionCounter Start()
    {
        var counter = new ConnectionCounter();
        counter._listener.Start();
        _ = counter.AcceptAsync();
        return counter;
    }

    public async Task WaitForAsync(int count)
    {
        for (var i = 0; i < 100 && Connections < count; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            // Stopped.
        }
    }
}
