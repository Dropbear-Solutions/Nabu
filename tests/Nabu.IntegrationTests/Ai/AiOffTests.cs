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
