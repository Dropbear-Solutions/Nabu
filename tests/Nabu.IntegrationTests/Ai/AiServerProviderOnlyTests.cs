using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nabu.Core.Ai;
using Nabu.Infrastructure.Ai;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Ai;

/// <summary>
/// Class fixture for <see cref="AiServerProviderOnlyTests"/>: AI on for the server, with <see cref="FakeAi"/> as its
/// provider, but <c>AI:AllowWorkspaceProviders</c> false. Workspace "Locked" (AI on, the server's provider): Olive (Owner).
/// </summary>
public sealed class AiServerProviderOnlyFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Workspace = "Locked";
    public const string Olive = "olive@locked.example";

    public FakeAi Ai { get; } = new();

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString());

    public TestBrowser Owner { get; private set; } = null!;

    public Guid WorkspaceId { get; private set; }

    public async ValueTask InitializeAsync()
    {
        Factory.Settings["AI:Enabled"] = "true";
        Factory.Settings["AI:AllowWorkspaceProviders"] = "false";
        Factory.Settings["AI:Default:Provider"] = "OpenAiCompatible";
        Factory.Settings["AI:Default:Endpoint"] = "http://ai.test/v1";
        Factory.Settings["AI:Default:Model"] = "server-model";
        Factory.Settings["AI:MonthlyTokenLimitPerWorkspace"] = "1000000";
        Factory.ServiceOverrides.Add(services => services.AddSingleton<IAiClientFactory>(Ai));
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory, Olive, Workspace);
        WorkspaceId = await Factory.WorkspaceIdAsync(Workspace);
        await using var scope = Factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<AiSettingsService>().SaveAsync(
            WorkspaceId,
            await Factory.UserIdAsync(Olive),
            new AiSettingsInput(true, false, AiProvider.None, null, null, null, null, false, null),
            TestContext.Current.CancellationToken)).Should().BeNull();
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        await Factory.DisposeAsync();
    }
}

/// <summary>
/// AI-01 and AI-07 (ADR 0062): a workspace uses a provider of its own only if the server allows it
/// (<c>AI:AllowWorkspaceProviders</c>). While the server does not, the workspace's AI page offers only the server's
/// provider, saving a provider of its own is refused, and one saved while it was allowed is not used: every call goes
/// to the server's provider.
/// </summary>
public sealed class AiServerProviderOnlyTests(AiServerProviderOnlyFixture app) : IClassFixture<AiServerProviderOnlyFixture>
{
    private const string Page = "/w/locked/ai";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The server's provider as <c>AI:Default</c> sets it up: provider, address, model, and not the workspace's.</summary>
    private static (AiProvider, string?, string, bool) ServerProvider => (AiProvider.OpenAiCompatible, "http://ai.test/v1", "server-model", false);

    [Fact]
    public async Task The_AI_page_offers_only_the_server_s_provider_and_refuses_one_of_the_workspace_s_own_AI_01()
    {
        var page = await app.Owner.OpenAsync(Page);
        page.QuerySelector("#provider-server").Should().NotBeNull();
        page.QuerySelector("#provider-own").Should().BeNull("the server does not allow a provider of the workspace's own");
        page.QuerySelector("#own-provider").Should().BeNull();
        page.QuerySelector("input[name='Input.ApiKey']").Should().BeNull("there is no key to enter");

        // Posted anyway, as a hand-made form would: refused, and nothing of it is kept.
        var refused = await app.Owner.SubmitAndFollowAsync("#ai-settings", new Dictionary<string, string?>
        {
            ["Input.Enabled"] = "true",
            ["Input.UseOwnProvider"] = "true",
            ["Input.Provider"] = "Anthropic",
            ["Input.Model"] = "own-model",
            ["Input.ApiKey"] = "sk-ant-refused-key",
        });
        app.Owner.Messages().Should().Contain("This server does not let workspaces use a provider of their own.");
        refused.DocumentElement.OuterHtml.Should().NotContain("sk-ant-refused-key");
        var stored = await app.Factory.QueryAsync(db => db.WorkspaceAiSettings.AsNoTracking().SingleAsync(s => s.WorkspaceId == app.WorkspaceId, Ct));
        (stored.Enabled, stored.UseOwnProvider, stored.Model, stored.ProtectedApiKey).Should().Be((true, false, null, null));

        // The server's provider is still the workspace's to use.
        await app.Owner.OpenAsync(Page);
        await app.Owner.SubmitAndFollowAsync("#ai-settings", new Dictionary<string, string?> { ["Input.Enabled"] = "true", ["Input.UseOwnProvider"] = "false" });
        app.Owner.Messages().Should().Contain("AI settings saved.");
    }

    [Fact]
    public async Task A_provider_the_workspace_saved_while_it_was_allowed_is_not_used_once_the_server_stops_allowing_it_AI_07()
    {
        // Saved while the server allowed workspaces their own provider, with a key.
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var allowing = new FixedOptions<AiOptions>(new AiOptions { Enabled = true, AllowWorkspaceProviders = true, MonthlyTokenLimitPerWorkspace = 1_000_000 });
            var then = ActivatorUtilities.CreateInstance<AiSettingsService>(scope.ServiceProvider, (IOptionsMonitor<AiOptions>)allowing);
            (await then.SaveAsync(
                app.WorkspaceId,
                await app.Factory.UserIdAsync(AiServerProviderOnlyFixture.Olive),
                new AiSettingsInput(true, true, AiProvider.Anthropic, null, "own-model", null, "sk-ant-earlier-key", false, null),
                Ct)).Should().BeNull();
        }

        try
        {
            var stored = await app.Factory.QueryAsync(db => db.WorkspaceAiSettings.AsNoTracking().SingleAsync(s => s.WorkspaceId == app.WorkspaceId, Ct));
            (stored.UseOwnProvider, stored.Provider, stored.Model, stored.ProtectedApiKey is null).Should().Be((true, AiProvider.Anthropic, "own-model", false));

            // Now the server does not allow it: AI still works, with the server's provider, and the workspace's key is never sent.
            await using (var scope = app.Factory.Services.CreateAsyncScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<AiSettingsService>();
                var connection = (await settings.ConnectionAsync(app.WorkspaceId, Ct))!;
                (connection.Provider, connection.Endpoint, connection.Model, connection.WorkspaceOwned).Should().Be(ServerProvider);
                connection.ApiKey.Should().BeNullOrEmpty("the workspace's key is not used");
                (await settings.StatusAsync(app.WorkspaceId, Ct)).Available.Should().BeTrue();
            }

            var guideId = await app.Factory.CreateTextGuideAsync(AiServerProviderOnlyFixture.Olive, "Server only", steps: ["click save"]);
            app.Ai.Reset();
            app.Ai.Answer("""{"steps": [{"number": 1, "text": "Click **Save**"}]}""");
            var response = await app.Owner.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions", new { kind = "StepText" });
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            var request = app.Ai.Requests.Should().ContainSingle().Subject;
            (request.Connection.Provider, request.Connection.Endpoint, request.Connection.Model, request.Connection.WorkspaceOwned)
                .Should().Be(ServerProvider, "the server's provider answers, not the one the workspace saved");
            request.Connection.ApiKey.Should().BeNullOrEmpty();
            request.Model.Should().Be("server-model");
            (await app.Factory.QueryAsync(db => db.AiUsage.AsNoTracking().Where(u => u.WorkspaceId == app.WorkspaceId).OrderByDescending(u => u.Id).Select(u => u.Model).FirstAsync(Ct)))
                .Should().Be("server-model");

            // The AI page does not offer the saved provider either.
            (await app.Owner.OpenAsync(Page)).QuerySelector("#provider-own").Should().BeNull();
        }
        finally
        {
            // Back to the server's provider for the other tests.
            await GuideData.ExecuteAsync(app.Factory, db => db.WorkspaceAiSettings.Where(s => s.WorkspaceId == app.WorkspaceId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.UseOwnProvider, false).SetProperty(s => s.Provider, AiProvider.None).SetProperty(s => s.Model, (string?)null).SetProperty(s => s.ProtectedApiKey, (string?)null), Ct));
        }
    }

    /// <summary>Options as they were at another time: the server's settings while it still allowed something.</summary>
    private sealed class FixedOptions<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
