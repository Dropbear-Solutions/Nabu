using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Guides;
using Nabu.Core.Privacy;
using Nabu.Infrastructure.Privacy;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Library;
using static Nabu.IntegrationTests.Recordings.Recorder;

namespace Nabu.IntegrationTests.Privacy;

/// <summary>
/// PRV-03, PRV-06 and PRV-10 (ADR 0042): screenshots are read on the server with Tesseract, what the detectors find is
/// blurred before the guide is saved, and the same kinds of text are masked in the steps' words.
/// </summary>
public sealed class RedactionPipelineTests(GuideFixture app) : IClassFixture<GuideFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_server_reads_words_and_finds_what_to_blur()
    {
        var image = TestImages.WithText(1000, 200, "Signed in as anna@example.com today", "Call +44 20 7946 0958 for help");
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var ocr = scope.ServiceProvider.GetRequiredService<IOcrEngine>();
        ocr.IsAvailable.Should().BeTrue("Tesseract is installed wherever the tests run (CI installs tesseract-ocr)");

        var lines = await ocr.ReadAsync(image, Ct);
        var email = lines!.SelectMany(l => l.Words).Should().ContainSingle(w => w.Text == "anna@example.com").Subject;
        email.Box.X.Should().BeInRange(180, 320, "the word starts after \"Signed in as\"");
        email.Box.Y.Should().BeInRange(30, 70);

        var service = scope.ServiceProvider.GetRequiredService<RedactionService>();
        var redaction = new WorkspaceRedaction(DetectionOptions.Default, OriginalsPolicy.KeepForAdmins, 7);
        var found = await service.DetectAsync(image, 1000, 200, redaction, Ct);
        found.Select(r => r.Kind).Should().BeEquivalentTo([RedactionKind.Email, RedactionKind.Phone]);
        var box = found.Single(r => r.Kind == RedactionKind.Email).Box;
        (box.X <= email.Box.X && box.Right >= email.Box.Right && box.Y <= email.Box.Y && box.Bottom >= email.Box.Bottom).Should().BeTrue("the blur covers the whole word");
        found.Should().AllSatisfy(r => r.Kept.Should().BeFalse("every detected region waits for review"));

        (await service.DetectAsync(image, 1000, 200, redaction with { Detection = null }, Ct)).Should().BeEmpty("a workspace can turn automatic redaction off");
    }

    [Fact]
    public async Task A_recorded_guide_is_saved_with_its_screenshots_redacted_and_its_text_masked()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var id = await StartAsync(ed, acme);
        var screenshot = TestImages.WithText(1280, 720, "Account settings", "Signed in as anna@example.com", "Card 4111 1111 1111 1111");
        (await UploadAsync(ed, id, Navigate(1, title: "Settings for anna@example.com"), screenshot)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await UploadAsync(ed, id, Input(2, "Email", "#email", "anna@example.com"), screenshot)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CompleteAsync(ed, id, 2)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();

        var steps = await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().Where(s => s.GuideId == id && s.Kind == StepKind.Step).OrderBy(s => s.SortOrder).ToListAsync(Ct));
        steps.Should().HaveCount(2);
        var view = StepView.Parse(steps[0].ViewJson);
        view.Redactions.Select(r => r.Kind).Should().Contain([RedactionKind.Email, RedactionKind.CardNumber]);
        view.PendingRedactions.Should().Be(view.Redactions.Count, "nobody has reviewed them yet");

        // PRV-06: the same text is masked in the words of the steps.
        steps[1].TypedValue.Should().Be(SensitiveText.Mask);
        steps[1].InstructionText.Should().Contain(SensitiveText.Mask).And.NotContain("anna@example.com");
        steps[0].PageTitle.Should().Be("Settings for " + SensitiveText.Mask);
        steps.Should().AllSatisfy(s => s.FlattenDueUtc.Should().BeCloseTo(DateTime.UtcNow.AddDays(Core.Workspaces.Workspace.DefaultRedactionReviewDays), TimeSpan.FromMinutes(5), "what was detected can be reviewed for the workspace's review time (PRV-07)"));
    }

    [Fact]
    public async Task Acceptance_4_an_email_a_phone_a_card_an_IBAN_and_an_API_key_are_blurred_and_masked()
    {
        // v0.5 acceptance 4, on the server's side: whatever the extension sent, the five kinds are found in the
        // screenshot by OCR (PRV-03) and masked in the words of the steps (PRV-06).
        string[] values = ["anna@example.com", "+44 20 7946 0958", "4111 1111 1111 1111", "GB82 WEST 1234 5698 7654 32", "AKIAIOSFODNN7EXAMPLE"];
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var id = await StartAsync(ed, await app.Factory.WorkspaceIdAsync(GuideFixture.Acme));
        var screenshot = TestImages.WithText(1400, 720, "Payment details", "Email " + values[0], "Phone " + values[1], "Card " + values[2], "IBAN " + values[3], "Key " + values[4]);
        (await UploadAsync(ed, id, Navigate(1, title: "Payment details"), screenshot)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        for (var i = 0; i < values.Length; i++)
        {
            (await UploadAsync(ed, id, Input(i + 2, "Value " + (i + 1), "#value" + (i + 1), values[i]))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await CompleteAsync(ed, id, values.Length + 1)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();

        var steps = await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().Where(s => s.GuideId == id && s.Kind == StepKind.Step).OrderBy(s => s.SortOrder).ToListAsync(Ct));
        steps.Should().HaveCount(values.Length + 1);
        StepView.Parse(steps[0].ViewJson).Redactions.Select(r => r.Kind).Distinct().Should().BeEquivalentTo(
            [RedactionKind.Email, RedactionKind.Phone, RedactionKind.CardNumber, RedactionKind.Iban, RedactionKind.ApiKey],
            "each of the five is blurred in the screenshot");
        steps.Skip(1).Should().AllSatisfy(s =>
        {
            s.TypedValue.Should().Be(SensitiveText.Mask);
            s.InstructionText.Should().Contain(SensitiveText.Mask);
        });
        var stored = string.Join("\n", steps.Select(s => string.Join("\n", s.InstructionText, s.InstructionHtml, s.TypedValue, s.TargetJson, s.PageTitle)));
        foreach (var value in values)
        {
            stored.Should().NotContain(value, "no step keeps the value in its words");
        }
    }

    [Fact]
    public async Task PRV_06_the_generated_title_and_the_recorded_target_are_masked_too()
    {
        using var ed = await app.BearerAsync(GuideFixture.Ed);
        var acme = await app.Factory.WorkspaceIdAsync(GuideFixture.Acme);
        var id = await StartAsync(ed, acme);
        (await UploadAsync(ed, id, Navigate(1), Screenshot())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await UploadAsync(ed, id, Click(2, "Send to anna@example.com", "[title='anna@example.com']"), Screenshot())).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CompleteAsync(ed, id, 2)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await app.Factory.RunJobsAsync();

        // The title is made from the label of what was clicked (GEN-04): it reaches guide.created and webhooks.
        var guide = await GuideData.QueryAsync(app.Factory, db => db.Guides.AsNoTracking().SingleAsync(g => g.Id == id, Ct));
        guide.Title.Should().Contain(SensitiveText.Mask).And.NotContain("anna@example.com");
        (await app.Factory.EventsAsync("guide.created")).Where(e => e.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase))
            .Should().ContainSingle().Which.Should().NotContain("anna@example.com");

        var click = await GuideData.QueryAsync(app.Factory, db => db.Steps.AsNoTracking().Where(s => s.GuideId == id && s.Kind == StepKind.Step).OrderBy(s => s.SortOrder).Skip(1).FirstAsync(Ct));
        click.TargetJson.Should().NotBeNull().And.NotContain("anna@example.com");
        using var target = System.Text.Json.JsonDocument.Parse(click.TargetJson!);
        target.RootElement.GetProperty("label").GetString().Should().Be("Send to " + SensitiveText.Mask);
        target.RootElement.GetProperty("selector").GetString().Should().Be($"[title='{SensitiveText.Mask}']");
        click.InstructionText.Should().NotContain("anna@example.com");
    }
}
