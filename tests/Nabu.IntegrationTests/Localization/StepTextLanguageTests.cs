using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Infrastructure.Identity;
using Nabu.IntegrationTests.Accounts;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;
using Nabu.IntegrationTests.Recordings;

namespace Nabu.IntegrationTests.Localization;

/// <summary>
/// L10N-03 (ADR 0029): a guide is written in the language of the person who recorded it. Nabu ships in English only
/// (Q6), so the test-only pseudo-language stands in for a Finnish translation: every word Nabu writes comes back
/// accented and wrapped in ⟦ ⟧, and every name taken from the recorded page stays as it was recorded.
/// </summary>
public sealed class StepTextLanguageTests(SqlServerFixture sql)
{
    private const string Finnish = "fi-FI";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_guide_is_written_in_the_language_of_the_person_who_recorded_it()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()).WithPseudoLocale(standingInFor: Finnish);
        factory.AllowExtension();
        using var owner = new TestBrowser(factory);
        await owner.SetupOwnerAsync(factory);
        using var api = factory.BearerClient(await factory.AccessTokenAsync(owner));
        object[] events =
        [
            Recorder.Navigate(1),
            Recorder.Click(2, "New expense", "#new"),
            Recorder.Input(3, "Amount", "#amount", "42"),
            Recorder.Click(4, "Save", "#save"),
        ];

        await SetCultureAsync(factory, Finnish);
        var finnish = await GuideAsync(factory, await Recorder.RecordGuideAsync(factory, api, events));

        finnish.Title.Should().Be(Pseudo("How to create a new {0} in {1}", "expense", "Example"));
        finnish.Language.Should().Be(Finnish, "the guide stores the language it is written in");
        finnish.Steps.Select(s => s.Text).Should().Equal(
            Pseudo("Go to {0}", "Expenses"),
            Pseudo("Click the {0} button", "New expense"),
            Pseudo("Type \"{0}\" into {1}", "42", "Amount"),
            Pseudo("Click the {0} button", "Save"));
        finnish.Steps.Should().AllSatisfy(s => PseudoLocalization.Untranslated(s.Text).Trim().Should().BeEmpty("every word Nabu writes comes from the resources"));
        finnish.Steps[3].Html.Should().Contain("<strong>Save</strong>", "names from the page are kept as recorded, in bold");

        // The same recording by someone whose profile is in English is written in English.
        await SetCultureAsync(factory, "en-GB");
        var english = await GuideAsync(factory, await Recorder.RecordGuideAsync(factory, api, events));

        english.Title.Should().Be("How to create a new expense in Example");
        english.Language.Should().Be("en-GB");
        english.Steps.Select(s => s.Text).Should().Equal("Go to Expenses", "Click the New expense button", "Type \"42\" into Amount", "Click the Save button");
    }

    /// <summary>A template as the pseudo-language writes it, its placeholders filled.</summary>
    private static string Pseudo(string template, params object[] values) =>
        string.Format(CultureInfo.InvariantCulture, CompositeFormat.Parse(PseudoLocalization.Pseudo(template)), values);

    private static async Task SetCultureAsync(NabuAppFactory factory, string culture)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var user = await users.FindByEmailAsync("owner@example.com");
        user.Should().NotBeNull();
        user!.Culture = culture;
        (await users.UpdateAsync(user)).Succeeded.Should().BeTrue();
    }

    private static async Task<WrittenGuide> GuideAsync(NabuAppFactory factory, RecordingDto recording)
    {
        recording.GuideId.Should().NotBeNull(recording.FailureReason);
        var id = recording.GuideId!.Value;
        return await GuideData.QueryAsync(factory, db => db.Guides
            .Where(g => g.Id == id)
            .Select(g => new WrittenGuide(g.Title, g.Language, g.Steps.OrderBy(s => s.SortOrder).Select(s => new WrittenStep(s.InstructionText, s.InstructionHtml)).ToList()))
            .SingleAsync(Ct));
    }

    private sealed record WrittenGuide(string Title, string Language, List<WrittenStep> Steps);

    private sealed record WrittenStep(string Text, string Html);
}
