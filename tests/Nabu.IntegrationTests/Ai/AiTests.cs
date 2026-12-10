using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Ai;
using Nabu.Core.Guides;
using Nabu.Core.Pages;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Ai;
using Nabu.Infrastructure.Permissions;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using SkiaSharp;

namespace Nabu.IntegrationTests.Ai;

/// <summary>
/// Class fixture for AI tests: AI on for the server, with <see cref="FakeAi"/> as its only provider. Workspace "Robots"
/// (AI on, the server's provider): Olive (Owner), Ed (Editor).
/// </summary>
public sealed class AiFixture(SqlServerFixture sql) : IAsyncLifetime
{
    public const string Workspace = "Robots";
    public const string Olive = "olive@ai.example";
    public const string Ed = "ed@ai.example";

    public FakeAi Ai { get; } = new();

    /// <summary>The server's <c>AI:PromptsPath</c> folder: empty, so Nabu's own wording is used until a test adds a file.</summary>
    public string PromptsPath { get; } = Directory.CreateTempSubdirectory("nabu-prompts-").FullName;

    public NabuAppFactory Factory { get; } = new(sql.NewDatabaseConnectionString()) { CaptureEmail = true };

    public TestBrowser Owner { get; private set; } = null!;

    public TestBrowser Editor { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Factory.Settings["AI:Enabled"] = "true";
        Factory.Settings["AI:Default:Provider"] = "OpenAiCompatible";
        Factory.Settings["AI:Default:Endpoint"] = "http://ai.test/v1";
        Factory.Settings["AI:Default:Model"] = "test-model";
        Factory.Settings["AI:Default:VisionModel"] = "test-vision";
        Factory.Settings["AI:MonthlyTokenLimitPerWorkspace"] = "1000000";
        Factory.Settings["AI:PromptsPath"] = PromptsPath;
        Factory.ServiceOverrides.Add(services => services.AddSingleton<IAiClientFactory>(Ai));
        Owner = new TestBrowser(Factory);
        await Owner.SetupOwnerAsync(Factory, Olive, Workspace);
        Editor = await Owner.AddMemberAsync(Factory, Ed, WorkspaceRole.Editor);
        await TurnOnAsync(Olive, Workspace);
    }

    /// <summary>Turns AI on for a workspace, with the server's provider and optionally a monthly limit.</summary>
    public async Task TurnOnAsync(string adminEmail, string workspace, long? limit = null)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var error = await scope.ServiceProvider.GetRequiredService<AiSettingsService>().SaveAsync(
            await Factory.WorkspaceIdAsync(workspace),
            await Factory.UserIdAsync(adminEmail),
            new AiSettingsInput(true, false, AiProvider.None, null, null, null, null, false, limit),
            TestContext.Current.CancellationToken);
        error.Should().BeNull();
    }

    public async ValueTask DisposeAsync()
    {
        Owner.Dispose();
        Editor.Dispose();
        await Factory.DisposeAsync();
        Directory.Delete(PromptsPath, recursive: true);
    }
}

/// <summary>
/// WP-13 (ADR 0062), v1.0 acceptance: AI suggestions come back as suggestions with a diff and change nothing until
/// accepted (AI-02, AI-03, AI-05); a vision model names an unknown control from a flattened crop (AI-04); every call is
/// logged and a workspace's monthly limit turns AI off with a clear message (AI-07); and only masked text and flattened
/// screenshots ever reach the provider (AI-08), in the guide's language (L10N-03).
/// </summary>
public sealed class AiTests(AiFixture app) : IClassFixture<AiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Step_text_suggestions_change_nothing_until_accepted_and_accepting_keeps_a_version_first()
    {
        var guideId = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Saving a form", steps: ["click save", "type the name"]);
        app.Ai.Answer("""{"steps": [{"number": 1, "text": "Click **Save**"}, {"number": 2, "text": "Type the **Name**"}]}""");

        var made = await SuggestAsync(guideId, "StepText");
        var suggestions = made.GetProperty("suggestions").EnumerateArray().ToList();
        suggestions.Should().HaveCount(2);
        suggestions[0].GetProperty("kind").GetString().Should().Be("StepText");
        suggestions[0].GetProperty("stepNumber").GetInt32().Should().Be(1);
        suggestions[0].GetProperty("after").GetString().Should().Be("<p>Click <strong>Save</strong></p>");
        suggestions[0].GetProperty("diff").EnumerateArray().Select(s => s.GetProperty("kind").GetString()).Should().Contain(["Removed", "Added"], "the change is shown word by word");

        (await StepTextsAsync(guideId)).Should().Equal(["click save", "type the name"], "a suggestion changes nothing by itself");
        (await VersionKindsAsync(guideId)).Should().BeEmpty();

        var accepted = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/{suggestions[0].GetProperty("id").GetGuid()}/accept");
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync(Ct));
        (await accepted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("versionNumber").GetInt32().Should().BeGreaterThan(0);
        (await StepTextsAsync(guideId)).Should().Equal(["Click Save", "type the name"]);
        (await VersionKindsAsync(guideId)).Should().Equal([GuideVersionKind.BeforeAiChange], "the guide as it was is kept before the first AI change");

        // The second suggestion of the same request needs no version of its own.
        var second = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/{suggestions[1].GetProperty("id").GetGuid()}/accept");
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StepTextsAsync(guideId)).Should().Equal(["Click Save", "Type the Name"]);
        (await VersionKindsAsync(guideId)).Should().Equal([GuideVersionKind.BeforeAiChange]);

        var again = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/{suggestions[1].GetProperty("id").GetGuid()}/reject");
        again.StatusCode.Should().Be(HttpStatusCode.Conflict, "a suggestion is decided once");
        (await PendingAsync(guideId)).Should().BeEmpty();
    }

    [Fact]
    public async Task EDT07_a_new_wording_keeps_the_callouts_inside_a_step_and_their_text_is_not_sent()
    {
        var guideId = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Closing the month", steps: ["click close"]);
        const string callout = "<div class=\"nabu-callout\" data-callout=\"warning\"><p>Closing cannot be undone.</p></div>";
        await GuideData.ExecuteAsync(app.Factory, async db => await db.Steps.Where(s => s.GuideId == guideId).ExecuteUpdateAsync(
            u => u.SetProperty(s => s.InstructionHtml, "<p>click close</p>" + callout).SetProperty(s => s.InstructionText, "click close Closing cannot be undone."), Ct));
        app.Ai.Reset();
        app.Ai.Answer("""{"steps": [{"number": 1, "text": "Click **Close month**"}]}""");

        var made = await SuggestAsync(guideId, "StepText");

        app.Ai.Requests.Should().ContainSingle().Which.AllText.Should().Contain("click close").And.NotContain("cannot be undone", "the AI rewords the step, not its callouts");
        var suggestion = made.GetProperty("suggestions").EnumerateArray().Should().ContainSingle().Subject;
        suggestion.GetProperty("after").GetString().Should().Be("<p>Click <strong>Close month</strong></p>" + callout);
        var accepted = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/{suggestion.GetProperty("id").GetGuid()}/accept");
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync(Ct));
        (await RowsAsync(guideId)).Single().InstructionHtml.Should().Contain("Close month").And.Contain("data-callout=\"warning\"").And.Contain("Closing cannot be undone.");
    }

    [Fact]
    public async Task AI06_a_document_from_guides_is_a_draft_page_of_the_template_s_outline_that_ends_with_its_sources()
    {
        var first = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Opening an account", steps: ["Type alice@example.com in Email", "Click Open"]);
        var second = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Closing an account", steps: ["Click Close"]);
        var hidden = await app.Factory.CreateTextGuideAsync(AiFixture.Olive, "Olive's own notes", steps: ["Click secret"]);
        app.Ai.Reset();
        app.Ai.Answer("""
            {"title": "Account procedure", "blocks": [
              {"type": "heading", "level": 2, "text": "Purpose"},
              {"type": "text", "text": "How to open and close an **account**.\n\n- Open it\n- Close it"},
              {"type": "heading", "level": 3, "text": "Procedure"},
              {"type": "text", "text": "Type the email in **Email**, then click **Open**."}]}
            """);

        // SEC-15: a guide the person cannot read is refused before anything is sent.
        var refused = await app.Editor.SendJsonAsync(HttpMethod.Post, "/api/v1/ai/documents", new { guideIds = new[] { first, hidden }, template = "sop" });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        app.Ai.Requests.Should().BeEmpty();

        var response = await app.Editor.SendJsonAsync(HttpMethod.Post, "/api/v1/ai/documents", new { guideIds = new[] { first, second }, template = "sop", instruction = "For the front desk team" });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var pageId = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("pageId").GetGuid();
        var request = app.Ai.Requests.Should().ContainSingle().Subject;
        request.AllText.Should().Contain("Roles and responsibilities", "the template's outline is followed")
            .And.Contain("For the front desk team").And.Contain("Opening an account").And.Contain("Closing an account")
            .And.NotContain("alice@example.com", "AI-08: only masked text leaves the server").And.NotContain("Click secret");
        request.Images.Should().BeEmpty();

        var page = await app.Factory.QueryAsync(db => db.Pages.AsNoTracking().SingleAsync(p => p.Id == pageId, Ct));
        page.Title.Should().Be("Account procedure");
        page.OwnerId.Should().Be(await app.Factory.UserIdAsync(AiFixture.Ed));
        page.Status.Should().Be(GuideStatus.Draft, "nothing is published until someone does it (EDT-12, ADR 0074)");
        var blocks = await app.Factory.QueryAsync(db => db.PageBlocks.AsNoTracking().Where(b => b.PageId == pageId).OrderBy(b => b.SortOrder).ToListAsync(Ct));
        blocks.Select(b => b.Kind).Should().Equal(
            PageBlockKind.Heading, PageBlockKind.Text, PageBlockKind.Heading, PageBlockKind.Text, PageBlockKind.Heading, PageBlockKind.Guide, PageBlockKind.Guide);
        blocks[1].Html.Should().Be("<p>How to open and close an <strong>account</strong>.</p><ul><li>Open it</li><li>Close it</li></ul>");
        blocks[2].Level.Should().Be(3);
        blocks[4].Text.Should().Be("Sources");
        blocks.Where(b => b.Kind == PageBlockKind.Guide).Select(b => b.GuideId).Should().Equal([first, second], "the page links back to its guides, in order");
        (await app.Factory.QueryAsync(db => db.AiUsage.AsNoTracking().OrderByDescending(u => u.CreatedUtc).Select(u => u.Feature).FirstAsync(Ct)))
            .Should().Be(AiFeature.Document);
    }

    [Fact]
    public async Task AI06_a_document_can_follow_a_template_of_the_workspace_s_own()
    {
        var guideId = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Answering the phone", steps: ["Click Answer"]);
        var other = await app.Factory.CreateTextGuideAsync(AiFixture.Olive, "Shared desk notes", steps: ["Click Notes"]);
        var template = new WorkspacePageTemplate
        {
            WorkspaceId = await app.Factory.WorkspaceIdAsync(AiFixture.Workspace),
            Name = "Desk handbook",
            Description = "How the front desk works",
            Content = new Nabu.Infrastructure.Pages.PageSnapshot("Desk handbook", [
                new(PageBlockKind.Heading, string.Empty, "Who answers", 2),
                new(PageBlockKind.Text, "<p>Name the person on duty</p>", "Name the person on duty"),
                new(PageBlockKind.Guide, string.Empty, string.Empty, GuideId: other),
                new(PageBlockKind.Heading, string.Empty, "After hours", 3),
            ]).ToJson(),
            CreatedById = await app.Factory.UserIdAsync(AiFixture.Olive),
            CreatedUtc = DateTime.UtcNow,
        };
        await GuideData.ExecuteAsync(app.Factory, async db =>
        {
            db.WorkspacePageTemplates.Add(template);
            await db.SaveChangesAsync(Ct);
        });
        app.Ai.Reset();
        app.Ai.Answer("""
            {"title": "Desk handbook", "blocks": [{"type": "heading", "level": 2, "text": "Who answers"}, {"type": "text", "text": "Whoever is on duty."}]}
            """);

        var response = await app.Editor.SendJsonAsync(HttpMethod.Post, "/api/v1/ai/documents", new { guideIds = new[] { guideId }, template = template.Id.ToString() });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        app.Ai.Requests.Should().ContainSingle().Which.AllText.Should().Contain("## Who answers").And.Contain("(Name the person on duty)")
            .And.Contain("### After hours").And.Contain("Desk handbook", "PAG-05: the workspace's own template is the outline");
        var pageId = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("pageId").GetGuid();
        (await app.Factory.QueryAsync(db => db.Pages.AsNoTracking().SingleAsync(p => p.Id == pageId, Ct))).Status.Should().Be(GuideStatus.Draft);
        (await app.Factory.QueryAsync(db => db.PageBlocks.AsNoTracking().Where(b => b.PageId == pageId).Select(b => b.GuideId).ToListAsync(Ct)))
            .Should().NotContain(other, "the page holds the AI's text and its sources");

        // An ID that is no template of this workspace is refused before anything is sent.
        app.Ai.Reset();
        var unknown = await app.Editor.SendJsonAsync(HttpMethod.Post, "/api/v1/ai/documents", new { guideIds = new[] { guideId }, template = Guid.CreateVersion7().ToString() });
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        app.Ai.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Only_masked_text_in_the_guide_s_language_reaches_the_AI()
    {
        var guideId = await app.Factory.CreateTextGuideAsync(
            AiFixture.Ed,
            "Paying alice@example.com",
            description: "Card 4111 1111 1111 1111",
            steps: ["Type alice@example.com in To", "Type 4111 1111 1111 1111 in Card number", "Click Pay"]);
        await GuideData.ExecuteAsync(app.Factory, async db => await db.Guides.Where(g => g.Id == guideId).ExecuteUpdateAsync(u => u.SetProperty(g => g.Language, "de-DE"), Ct));
        app.Ai.Reset();
        app.Ai.Answer("""{"steps": [{"number": 3, "text": "Klicken Sie auf **Bezahlen**"}]}""", """{"title": "Bezahlen", "description": "Wie man bezahlt.", "summary": "- Bezahlen"}""");

        await SuggestAsync(guideId, "StepText");
        await SuggestAsync(guideId, "Overview");

        app.Ai.Requests.Should().HaveCount(2);
        foreach (var request in app.Ai.Requests)
        {
            request.AllText.Should().NotContain("alice@example.com").And.NotContain("4111").And.NotContain("1111 1111", "AI-08: only masked text leaves the server");
            request.AllText.Should().Contain("••••••");
            request.AllText.Should().Contain("Write in German (Germany).", "L10N-03: the AI writes in the guide's language");
            request.Images.Should().BeEmpty();
            request.Other.Should().BeEmpty();
            request.Model.Should().Be("test-model");
            request.Connection.WorkspaceOwned.Should().BeFalse();
        }
    }

    [Fact]
    public async Task AI02_the_provider_is_asked_for_json_in_the_shape_of_each_answer()
    {
        var guideId = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Shaped answers", steps: ["click save"]);
        app.Ai.Reset();
        app.Ai.Answer("""{"steps": [{"number": 1, "text": "Click **Save**"}]}""", """{"title": "Saving", "description": "How to save.", "summary": "- Save"}""");

        await SuggestAsync(guideId, "StepText");
        await SuggestAsync(guideId, "Overview");

        // Structured output: a JSON schema named after the answer's type, generated from it, with its property names as
        // Nabu reads them back.
        var (stepText, overview) = (app.Ai.Requests.First(), app.Ai.Requests.Last());
        var steps = JsonSchemaOf(stepText, "StepTextAnswer");
        steps.GetProperty("type").ToString().Should().Contain("object");
        var step = steps.GetProperty("properties").GetProperty("steps");
        step.GetProperty("type").ToString().Should().Contain("array");
        var item = step.GetProperty("items");
        item.GetProperty("properties").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["number", "text"]);
        item.GetProperty("properties").GetProperty("number").GetProperty("type").ToString().Should().Contain("integer");
        JsonSchemaOf(overview, "GuideOverviewAnswer").GetProperty("properties").EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(["title", "description", "summary"]);
        stepText.Options!.MaxOutputTokens.Should().Be(AiGateway.MaxOutputTokens);
    }

    [Fact]
    public async Task A_vision_model_gets_only_the_flattened_crop_around_the_target_of_a_step_marked_label_unknown()
    {
        var guide = await app.Factory.CreateGuideAsync(AiFixture.Ed, "Filing an expense");
        await GuideData.ExecuteAsync(app.Factory, async db => await db.Steps.Where(s => s.Id == guide.ImageStepId).ExecuteUpdateAsync(u => u.SetProperty(s => s.NeedsReview, true), Ct));
        app.Ai.Reset();
        app.Ai.Answer("""{"label": "New expense", "text": "Click the **New expense** button"}""");

        var made = await SuggestAsync(guide.Id, "ControlLabels");

        var suggestion = made.GetProperty("suggestions").EnumerateArray().Single();
        suggestion.GetProperty("kind").GetString().Should().Be("ControlLabel");
        suggestion.GetProperty("stepId").GetGuid().Should().Be(guide.ImageStepId);
        var request = app.Ai.Requests.Single();
        request.Model.Should().Be("test-vision", "screenshots go to the vision model");
        var image = request.Images.Single();
        image.MediaType.Should().Be("image/jpeg");
        using var picture = SKBitmap.Decode(image.Data.ToArray());

        // The highlight (250, 200, 80 × 30) with 200 pixels around it, inside the 400 × 300 screenshot.
        picture.Width.Should().Be(350);
        picture.Height.Should().Be(GuideData.ImageHeight);

        // The blurred stripes (x 40 to 200, y 40 to 100 of the original) start at x 0 of the crop and arrive blurred.
        var y = GuideData.Secret.Y + (GuideData.Secret.Height / 2);
        var detail = Enumerable.Range(1, GuideData.Secret.Right - 50 - 1).Average(x => Math.Abs(picture.GetPixel(x, y).Red - picture.GetPixel(x - 1, y).Red));
        detail.Should().BeLessThan(40, "AI-08: the picture is cut from the flattened rendition, never the original");

        var accepted = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guide.Id}/ai/suggestions/{suggestion.GetProperty("id").GetGuid()}/accept");
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        var step = await app.Factory.QueryAsync(db => db.Steps.AsNoTracking().SingleAsync(s => s.Id == guide.ImageStepId, Ct));
        step.InstructionText.Should().Be("Click the New expense button");
        step.NeedsReview.Should().BeFalse("a person has now accepted a name for the control");
    }

    [Fact]
    public async Task Tips_and_an_overview_are_suggestions_until_accepted_then_callouts_and_fields()
    {
        var guideId = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "untitled", steps: ["Open Settings", "Click Delete account", "Click Confirm"]);
        app.Ai.Answer(
            """{"prerequisites": ["An **Admin** role"], "tips": [], "warnings": [{"afterStep": 2, "text": "This cannot be undone."}]}""",
            """{"title": "Delete an account in **Settings**", "description": "For admins.", "summary": "- Open settings\n- Delete"}""");

        var tips = (await SuggestAsync(guideId, "Tips")).GetProperty("suggestions").EnumerateArray().ToList();
        var overview = (await SuggestAsync(guideId, "Overview")).GetProperty("suggestions").EnumerateArray().ToList();
        tips.Select(s => s.GetProperty("kind").GetString()).Should().BeEquivalentTo(["Prerequisite", "Warning"]);
        overview.Select(s => s.GetProperty("kind").GetString()).Should().BeEquivalentTo(["Title", "Description", "Summary"]);
        (await RowsAsync(guideId)).Should().HaveCount(3, "nothing is added until accepted");

        foreach (var id in new[] { tips.Single(s => s.GetProperty("kind").GetString() == "Warning"), overview.Single(s => s.GetProperty("kind").GetString() == "Title") }.Select(s => s.GetProperty("id").GetGuid()))
        {
            (await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/{id}/accept")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var rows = await RowsAsync(guideId);
        rows.Should().HaveCount(4);
        rows[2].Kind.Should().Be(StepKind.Callout, "the warning follows step 2");
        rows[2].CalloutStyle.Should().Be(CalloutStyle.Warning);
        rows[2].InstructionText.Should().Be("This cannot be undone.");
        var title = await app.Factory.QueryAsync(db => db.Guides.Where(g => g.Id == guideId).Select(g => g.Title).SingleAsync(Ct));
        title.Should().Be("Delete an account in Settings", "a title is plain text");
        (await PendingAsync(guideId)).Should().HaveCount(3, "the others wait for a decision");

        var rejected = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/reject-all");
        (await rejected.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rejected").GetInt32().Should().Be(3);
        (await RowsAsync(guideId)).Should().HaveCount(4);
    }

    [Fact]
    public async Task A_suggestion_for_text_edited_since_cannot_be_accepted()
    {
        var guideId = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Stale", steps: ["click ok"]);
        app.Ai.Answer("""{"steps": [{"number": 1, "text": "Click **OK**"}]}""");
        var id = (await SuggestAsync(guideId, "StepText")).GetProperty("suggestions")[0].GetProperty("id").GetGuid();
        await GuideData.ExecuteAsync(app.Factory, async db => await db.Steps.Where(s => s.GuideId == guideId).ExecuteUpdateAsync(u => u.SetProperty(s => s.InstructionHtml, "<p>Press OK</p>").SetProperty(s => s.InstructionText, "Press OK"), Ct));

        (await PendingAsync(guideId)).Single().GetProperty("stale").GetBoolean().Should().BeTrue();
        var accepted = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions/{id}/accept");
        accepted.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StepTextsAsync(guideId)).Should().Equal(["Press OK"], "the person's edit is never overwritten");
        (await VersionKindsAsync(guideId)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_unusable_answer_is_asked_for_once_more_and_every_call_is_logged()
    {
        var guideId = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Retry", steps: ["click a"]);
        app.Ai.Reset();
        app.Ai.Answer("""{"steps": [{"number": 7, "text": "Click **A**"}]}""", """Here you are: {"steps": [{"number": 1, "text": "Click **A**"}]}""");
        var before = await UsageCountAsync();

        var made = await SuggestAsync(guideId, "StepText");

        made.GetProperty("suggestions").GetArrayLength().Should().Be(1);
        app.Ai.Requests.Should().HaveCount(2);
        app.Ai.Requests.Last().AllText.Should().Contain("there is no step 7", "the AI is told what was wrong");
        var logged = await app.Factory.QueryAsync(db => db.AiUsage.AsNoTracking().OrderByDescending(u => u.Id).Take(2).ToListAsync(Ct));
        (await UsageCountAsync()).Should().Be(before + 2);
        logged.Should().AllSatisfy(u =>
        {
            u.Feature.Should().Be(AiFeature.StepText);
            u.Model.Should().Be("test-model");
            u.Prompt.Should().Be("step-text@1");
            u.InputTokens.Should().Be(100);
            u.OutputTokens.Should().Be(50);
            u.UserId.Should().NotBeNull();
        });
        logged.Select(u => u.Succeeded).Should().BeEquivalentTo([true, false]);
    }

    [Fact]
    public async Task The_monthly_limit_turns_AI_off_with_a_clear_message()
    {
        const string admin = "lena@limits.example";
        await app.Factory.CreateOwnerOfNewWorkspaceAsync(admin, "Limits");
        await app.TurnOnAsync(admin, "Limits", limit: 150);
        var guideId = await app.Factory.CreateTextGuideAsync(admin, "Limited", steps: ["click a"]);
        app.Ai.Reset();
        app.Ai.Answer("""{"steps": [{"number": 1, "text": "Click **A**"}]}""");

        (await AskAsServiceAsync(admin, guideId)).Error.Should().BeNull();

        // L10N-06 (ADR 0080): the day AI comes back is the day in the admin's time zone, in their culture.
        await GuideData.ExecuteAsync(app.Factory, db => db.Users.Where(u => u.Email == admin).ExecuteUpdateAsync(u => u.SetProperty(x => x.TimeZone, "Pacific/Honolulu"), Ct));
        AiSuggestResult refused;
        using (Nabu.Infrastructure.Localization.CultureScope.For("en-GB"))
        {
            refused = await AskAsServiceAsync(admin, guideId);
        }

        var honolulu = TimeZoneInfo.ConvertTimeFromUtc(refused.Status!.ResetsUtc, TimeZoneInfo.FindSystemTimeZoneById("Pacific/Honolulu"));
        honolulu.Day.Should().NotBe(refused.Status.ResetsUtc.Day, "AI comes back at midnight UTC, the evening before in Honolulu");
        refused.Error.Should().Be("This workspace has used its AI allowance for this month. AI is off until "
            + honolulu.ToString("d MMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("en-GB")) + ".");
        refused.Status.Off.Should().Be(AiOffReason.LimitReached);
        app.Ai.Requests.Should().HaveCount(1, "nothing is sent once the limit is reached");

        // The editor's AI panel says the same.
        using var browser = new TestBrowser(app.Factory);
        await browser.SignInAsync(admin);
        var panel = (await browser.OpenAsync($"/guides/{guideId}/edit")).QuerySelector("#ai-off")!;
        panel.HasAttribute("hidden").Should().BeFalse();
        panel.TextContent.Should().Be(refused.Error);
    }

    [Fact]
    public async Task The_admin_page_keeps_a_workspace_s_key_encrypted_and_shows_its_usage()
    {
        const string admin = "kim@keys.example";
        await app.Factory.CreateOwnerOfNewWorkspaceAsync(admin, "Keys");
        using var browser = new TestBrowser(app.Factory);
        await browser.SignInAsync(admin);
        var guideId = await app.Factory.CreateTextGuideAsync(admin, "Keyed", steps: ["click a"]);

        // AI is off for a workspace until its admin turns it on: no controls, and the API does not exist.
        (await browser.OpenAsync($"/guides/{guideId}/edit")).QuerySelector("#open-ai").Should().BeNull();
        (await browser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions", new { kind = "StepText" })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await browser.OpenAsync("/w/keys/ai");
        var saved = await browser.SubmitAndFollowAsync("#ai-settings", new Dictionary<string, string?>
        {
            ["Input.Enabled"] = "true",
            ["Input.UseOwnProvider"] = "true",
            ["Input.Provider"] = "Anthropic",
            ["Input.Model"] = "a-model",
            ["Input.ApiKey"] = "sk-ant-test-secret",
        });
        browser.Messages().Should().Contain("AI settings saved.");
        saved.DocumentElement.OuterHtml.Should().NotContain("sk-ant-test-secret", "a saved key is never shown again");
        var stored = await app.Factory.QueryAsync(db => db.WorkspaceAiSettings.AsNoTracking().SingleAsync(s => s.Model == "a-model", Ct));
        stored.ProtectedApiKey.Should().NotContain("sk-ant-test-secret", "AI-01: workspace keys are encrypted with Data Protection");
        var audit = await app.Factory.QueryAsync(db => db.OutboxMessages.AsNoTracking().Where(m => m.PayloadJson.Contains("ai.apiKey")).Select(m => m.PayloadJson).ToListAsync(Ct));
        audit.Should().ContainSingle().Which.Should().Contain("replaced").And.NotContain("sk-ant-test-secret");

        (await browser.OpenAsync($"/guides/{guideId}/edit")).QuerySelector("#open-ai").Should().NotBeNull("AI is on for the workspace now");
        app.Ai.Reset();
        app.Ai.Answer("""{"steps": [{"number": 1, "text": "Click **A**"}]}""");
        (await browser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions", new { kind = "StepText" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var request = app.Ai.Requests.Single();
        request.Connection.Should().Be(new AiConnection(AiProvider.Anthropic, null, "a-model", null, "sk-ant-test-secret", WorkspaceOwned: true));

        var page = await browser.OpenAsync("/w/keys/ai");
        page.QuerySelector("#ai-calls")!.TextContent.Should().Contain("a-model").And.Contain("Step text");
        page.QuerySelector("#ai-chart")!.GetAttribute("data-days").Should().Contain("\"tokens\":150");
        (await app.Editor.GetAsync("/w/robots/ai")).StatusCode.Should().NotBe(HttpStatusCode.OK, "the AI page is for owners and admins");
    }

    [Fact]
    public async Task AI02_the_server_s_then_the_workspace_s_own_wording_is_what_the_provider_gets()
    {
        const string admin = "pia@prompts.example";
        await app.Factory.CreateOwnerOfNewWorkspaceAsync(admin, "Prompts");
        await app.TurnOnAsync(admin, "Prompts");
        using var browser = new TestBrowser(app.Factory);
        await browser.SignInAsync(admin);
        var guideId = await app.Factory.CreateTextGuideAsync(admin, "Worded", steps: ["click a"]);
        var file = Path.Combine(app.PromptsPath, AiPrompts.StepText + ".txt");
        try
        {
            // A file in AI:PromptsPath replaces Nabu's wording for the whole server.
            await File.WriteAllTextAsync(file, "[system]\nSERVER RULES, in {{language}}.\n[user]\nSERVER ASKS about {{title}}:\n{{steps}}", Ct);
            var request = await AskAsync(browser, guideId);
            request.Messages[0].Role.Should().Be(Microsoft.Extensions.AI.ChatRole.System);
            request.Messages[0].Text.Should().Be("SERVER RULES, in English.");
            request.AllText.Should().Contain("SERVER ASKS about Worded:").And.Contain("click a").And.NotContain("careful technical writer");
            (await LastPromptLabelAsync()).Should().Be("step-text@server");
            (await browser.OpenAsync("/w/prompts/ai")).QuerySelector("#prompt-text-step-text")!.TextContent.Should().Contain("SERVER RULES", "the page shows the wording in use");

            // The workspace's own wording, saved on its AI page, wins over the server's.
            await browser.SubmitAndFollowAsync("#prompt-step-text form", new Dictionary<string, string?>
            {
                ["PromptText"] = "[system]\nWORKSPACE RULES, in {{language}}.\n[user]\nWORKSPACE ASKS about {{title}}:\n{{steps}}",
            });
            browser.Messages().Should().Contain("Prompt saved.");
            request = await AskAsync(browser, guideId);
            request.Messages[0].Text.Should().Be("WORKSPACE RULES, in English.");
            request.AllText.Should().Contain("WORKSPACE ASKS about Worded:").And.NotContain("SERVER");
            (await LastPromptLabelAsync()).Should().Be("step-text@workspace");

            // Another workspace still gets the server's.
            app.Ai.Reset();
            app.Ai.Answer("""{"steps": []}""");
            await SuggestAsync(await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Elsewhere", steps: ["click b"]), "StepText");
            app.Ai.Requests.Single().Messages[0].Text.Should().Be("SERVER RULES, in English.");

            // Going back to the server's wording, and with the file gone, to Nabu's.
            await browser.SubmitAndFollowAsync("#prompt-step-text form", new Dictionary<string, string?> { ["reset"] = "true" });
            browser.Messages().Should().Contain("The prompt is back to the server's.");
            (await AskAsync(browser, guideId)).Messages[0].Text.Should().Be("SERVER RULES, in English.");
            File.Delete(file);
            (await AskAsync(browser, guideId)).AllText.Should().Contain("careful technical writer");
            (await LastPromptLabelAsync()).Should().Be("step-text@1");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task The_editor_shows_the_AI_panel_while_AI_is_on()
    {
        var guideId = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Panel", steps: ["click a"]);
        var editor = await app.Editor.OpenAsync($"/guides/{guideId}/edit");
        editor.QuerySelector("#open-ai").Should().NotBeNull();
        foreach (var kind in new[] { "StepText", "Overview", "Tips", "ControlLabels" })
        {
            editor.QuerySelector($"#ai-panel [data-ai-request='{kind}']").Should().NotBeNull(kind);
        }

        // AI-06: the library offers a document made from the guides selected, with the page templates to follow.
        var library = await app.Editor.OpenAsync("/");
        library.QuerySelector("#bulk-bar #ai-document-open").Should().NotBeNull();
        library.QuerySelectorAll("#ai-document-dialog input[name='ai-document-template']").Select(i => i.GetAttribute("value"))
            .Should().Contain(["sop", "onboarding", "training", "runbook", "ticket-response", "blank"]);
        library.QuerySelectorAll("script[src*='/js/pages/ai-document.']").Should().ContainSingle();
    }

    [Fact]
    public async Task Another_workspace_gets_404_for_every_AI_route_even_with_AI_on_there()
    {
        const string mallory = "mallory@elsewhere.example";
        await app.Factory.CreateOwnerOfNewWorkspaceAsync(mallory, "Elsewhere");
        await app.TurnOnAsync(mallory, "Elsewhere");
        var edsGuide = await app.Factory.CreateTextGuideAsync(AiFixture.Ed, "Ed's secret steps", steps: ["click payroll"]);
        var mallorysGuide = await app.Factory.CreateTextGuideAsync(mallory, "Mallory's guide", steps: ["click here"]);
        app.Ai.Answer("""{"steps": [{"number": 1, "text": "Click **Payroll**"}]}""");
        var suggestionId = (await SuggestAsync(edsGuide, "StepText")).GetProperty("suggestions")[0].GetProperty("id").GetGuid();
        app.Ai.Reset();

        using var browser = new TestBrowser(app.Factory);
        await browser.SignInAsync(mallory);
        foreach (var (method, url) in new[]
        {
            (HttpMethod.Get, $"/api/v1/guides/{edsGuide}/ai/suggestions"),
            (HttpMethod.Post, $"/api/v1/guides/{edsGuide}/ai/suggestions"),
            (HttpMethod.Post, $"/api/v1/guides/{edsGuide}/ai/suggestions/{suggestionId}/accept"),
            (HttpMethod.Post, $"/api/v1/guides/{edsGuide}/ai/suggestions/{suggestionId}/reject"),
            (HttpMethod.Post, $"/api/v1/guides/{edsGuide}/ai/suggestions/reject-all"),
            // Ed's suggestion through a guide Mallory may edit.
            (HttpMethod.Post, $"/api/v1/guides/{mallorysGuide}/ai/suggestions/{suggestionId}/accept"),
            (HttpMethod.Post, $"/api/v1/guides/{mallorysGuide}/ai/suggestions/{suggestionId}/reject"),
        })
        {
            var response = await browser.SendJsonAsync(method, url, method == HttpMethod.Post && url.EndsWith("/suggestions", StringComparison.Ordinal) ? new { kind = "StepText" } : null);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{method} {url}");
        }

        app.Ai.Requests.Should().BeEmpty("nothing of Ed's guide went to the AI for Mallory");
        (await PendingAsync(edsGuide)).Select(p => p.GetProperty("id").GetGuid()).Should().Equal([suggestionId], "Ed's suggestion is untouched");
        (await StepTextsAsync(edsGuide)).Should().Equal(["click payroll"]);
    }

    private async Task<FakeAiRequest> AskAsync(TestBrowser browser, Guid guideId)
    {
        app.Ai.Reset();
        app.Ai.Answer("""{"steps": []}""");
        var response = await browser.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions", new { kind = "StepText" });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return app.Ai.Requests.Single();
    }

    /// <summary>AI-02: the JSON schema a request asked the provider to answer in, after checking it is one and its name.</summary>
    private static JsonElement JsonSchemaOf(FakeAiRequest request, string name)
    {
        var format = request.Options!.ResponseFormat.Should().BeOfType<Microsoft.Extensions.AI.ChatResponseFormatJson>().Subject;
        format.SchemaName.Should().Be(name);
        format.Schema.Should().NotBeNull("a JSON schema, not just any JSON");
        return format.Schema!.Value;
    }

    private Task<string> LastPromptLabelAsync() =>
        app.Factory.QueryAsync(db => db.AiUsage.AsNoTracking().OrderByDescending(u => u.Id).Select(u => u.Prompt).FirstAsync(Ct));

    private async Task<JsonElement> SuggestAsync(Guid guideId, string kind)
    {
        var response = await app.Editor.SendJsonAsync(HttpMethod.Post, $"/api/v1/guides/{guideId}/ai/suggestions", new { kind });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task<IReadOnlyList<JsonElement>> PendingAsync(Guid guideId)
    {
        var response = await app.Editor.GetAsync($"/api/v1/guides/{guideId}/ai/suggestions");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("suggestions").EnumerateArray()];
    }

    private async Task<AiSuggestResult> AskAsServiceAsync(string email, Guid guideId)
    {
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var access = await scope.ServiceProvider.GetRequiredService<IPermissionService>().FindGuideAsync(guideId, await app.Factory.UserIdAsync(email), Ct);
        return await scope.ServiceProvider.GetRequiredService<AiSuggestionService>().SuggestAsync(access!, AiSuggestionRequest.StepText, null, Ct);
    }

    private Task<List<string>> StepTextsAsync(Guid guideId) =>
        app.Factory.QueryAsync(db => db.Steps.AsNoTracking().Where(s => s.GuideId == guideId && s.DeletedUtc == null).OrderBy(s => s.SortOrder).Select(s => s.InstructionText).ToListAsync(Ct));

    private Task<List<Step>> RowsAsync(Guid guideId) =>
        app.Factory.QueryAsync(db => db.Steps.AsNoTracking().Where(s => s.GuideId == guideId && s.DeletedUtc == null).OrderBy(s => s.SortOrder).ToListAsync(Ct));

    private Task<List<GuideVersionKind>> VersionKindsAsync(Guid guideId) =>
        app.Factory.QueryAsync(db => db.GuideVersions.AsNoTracking().Where(v => v.GuideId == guideId).OrderBy(v => v.Number).Select(v => v.Kind).ToListAsync(Ct));

    private Task<int> UsageCountAsync() => app.Factory.QueryAsync(db => db.AiUsage.CountAsync(Ct));
}
