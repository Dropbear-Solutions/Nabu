using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Ai;
using Nabu.Core.Guides;
using Nabu.Core.Workspaces;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;

namespace Nabu.IntegrationTests.Ai;

/// <summary>
/// v1.0 acceptance criterion 3 with a real model: an Ollama server (the <c>ollama/ollama</c> image, MIT) with a very
/// small open model (<see cref="Model"/>, Apache-2.0), reached through Nabu's own OpenAI-compatible client, as an operator
/// sets it up in docs/ai.md. Both are downloaded when the fixture starts (the model only if <c>NABU_TEST_OLLAMA_MODELS</c>,
/// a folder kept between runs, does not have it yet), so these tests have a category and a CI job of their own ("AI with
/// a real Ollama server") and are left out of the main integration run. Nothing is sent outside the
/// test machine: the model runs in the container. The model's wording is not checked, only what Nabu does with it.
/// </summary>
public sealed class OllamaFixture(SqlServerFixture sql) : IAsyncLifetime
{
    /// <summary>The image, pinned; <c>NABU_TEST_OLLAMA_IMAGE</c> replaces it.</summary>
    public const string Image = "ollama/ollama:0.13.5";

    /// <summary>Qwen2.5 0.5B Instruct (about 400 MB, Apache-2.0): small enough for a CPU, and it follows instructions.</summary>
    public const string Model = "qwen2.5:0.5b";

    public const string Workspace = "Local AI";
    public const string Olive = "olive@ollama.example";
    public const string Ed = "ed@ollama.example";

    private IContainer? _ollama;

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public TestBrowser Editor { get; private set; } = null!;

    private TestBrowser Owner { get; set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = new ContainerBuilder(Environment.GetEnvironmentVariable("NABU_TEST_OLLAMA_IMAGE") is { Length: > 0 } image ? image : Image)
            .WithPortBinding(11434, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(11434).ForPath("/api/version")));
        if (Environment.GetEnvironmentVariable("NABU_TEST_OLLAMA_MODELS") is { Length: > 0 } models)
        {
            // A folder that keeps the downloaded model between runs (CI caches it).
            Directory.CreateDirectory(models);
            builder = builder.WithBindMount(Path.GetFullPath(models), "/root/.ollama");
        }

        _ollama = builder.Build();
        await _ollama.StartAsync();
        if ((await _ollama.ExecAsync(["ollama", "show", Model])).ExitCode != 0)
        {
            var pulled = await _ollama.ExecAsync(["ollama", "pull", Model]);
            pulled.ExitCode.Should().Be(0, pulled.Stderr);
        }

        // As docs/ai.md sets it up: the server's provider is Ollama's OpenAI-compatible address, with no key.
        Factory.Settings["AI:Enabled"] = "true";
        Factory.Settings["AI:Default:Provider"] = "OpenAiCompatible";
        Factory.Settings["AI:Default:Endpoint"] = $"http://{_ollama.Hostname}:{_ollama.GetMappedPublicPort(11434)}/v1";
        Factory.Settings["AI:Default:Model"] = Model;
        Factory.Settings["AI:TimeoutSeconds"] = "600";
        Factory.Settings["AI:MonthlyTokenLimitPerWorkspace"] = "1000000";
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory, Olive, Workspace);
        Editor = await Owner.AddMemberAsync(Factory, Ed, WorkspaceRole.Editor);
        await using var scope = Factory.Services.CreateAsyncScope();
        var error = await scope.ServiceProvider.GetRequiredService<Nabu.Infrastructure.Ai.AiSettingsService>().SaveAsync(
            await Factory.WorkspaceIdAsync(Workspace),
            await Factory.UserIdAsync(Olive),
            new Nabu.Infrastructure.Ai.AiSettingsInput(true, false, AiProvider.None, null, null, null, null, false, null),
            TestContext.Current.CancellationToken);
        error.Should().BeNull();
    }

    public async ValueTask DisposeAsync()
    {
        Owner?.Dispose();
        Editor?.Dispose();
        await Factory.DisposeAsync();
        if (_ollama is not null)
        {
            await _ollama.DisposeAsync();
        }
    }
}

/// <summary>
/// v1.0 acceptance criterion 3 (WP-13, ADR 0062) with Ollama: AI suggestions from a real model appear as diffs and apply
/// only when accepted (AI-02, AI-03); the call is logged with the tokens Ollama counted, which the monthly limit adds up
/// (AI-07). <see cref="AiTests"/> covers the rest with a fake provider that records every request (AI-08).
/// </summary>
[Trait("Category", "Ollama")]
public sealed class OllamaTests(OllamaFixture app) : IClassFixture<OllamaFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_real_model_suggests_step_text_as_a_diff_that_changes_nothing_until_accepted()
    {
        string[] written = ["clik teh save buton", "typ the custmer nmae in teh name feild"];
        var guideId = await app.Factory.CreateTextGuideAsync(OllamaFixture.Ed, "Saving a customer", steps: written);

        var response = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions", new { kind = "StepText" });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var suggestions = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("suggestions").EnumerateArray().ToList();

        // What the model wrote is its own; what Nabu does with it is checked.
        suggestions.Should().NotBeEmpty("the model rewords steps this badly written");
        foreach (var suggestion in suggestions)
        {
            suggestion.GetProperty("kind").GetString().Should().Be("StepText");
            suggestion.GetProperty("stepNumber").GetInt32().Should().BeInRange(1, written.Length);
            suggestion.GetProperty("after").GetString().Should().NotBeNullOrWhiteSpace();
            suggestion.GetProperty("diff").EnumerateArray().Select(d => d.GetProperty("kind").GetString())
                .Should().Contain(k => k == "Added" || k == "Removed", "a suggestion is shown as what it changes");
        }

        (await StepTextsAsync(guideId)).Should().Equal(written, "a suggestion changes nothing by itself");
        (await VersionKindsAsync(guideId)).Should().BeEmpty();

        // AI-07: the call is logged with the tokens Ollama reported, which the workspace's monthly limit counts.
        var usage = await app.Factory.QueryAsync(db => db.AiUsage.AsNoTracking().Where(u => u.Feature == AiFeature.StepText).ToListAsync(Ct));
        usage.Should().ContainSingle().Which.Should().Match<AiUsage>(u => u.Succeeded && u.Model == OllamaFixture.Model && u.InputTokens > 0 && u.OutputTokens > 0);

        var first = suggestions[0];
        var number = first.GetProperty("stepNumber").GetInt32();
        var accepted = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/{first.GetProperty("id").GetGuid()}/accept");
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync(Ct));
        var texts = await StepTextsAsync(guideId);
        texts[number - 1].Should().NotBe(written[number - 1], "accepting applies the model's wording");
        texts.Where((_, i) => i != number - 1).Should().Equal(written.Where((_, i) => i != number - 1), "only the accepted step changed");
        (await VersionKindsAsync(guideId)).Should().Equal([GuideVersionKind.BeforeAiChange], "the guide as it was is kept first");
    }

    private Task<List<string>> StepTextsAsync(Guid guideId) =>
        app.Factory.QueryAsync(db => db.Steps.AsNoTracking().Where(s => s.GuideId == guideId && s.DeletedUtc == null).OrderBy(s => s.SortOrder).Select(s => s.InstructionText).ToListAsync(Ct));

    private Task<List<GuideVersionKind>> VersionKindsAsync(Guid guideId) =>
        app.Factory.QueryAsync(db => db.GuideVersions.AsNoTracking().Where(v => v.GuideId == guideId).OrderBy(v => v.Number).Select(v => v.Kind).ToListAsync(Ct));
}
