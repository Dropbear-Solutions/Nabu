using System.Globalization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Workspaces;
using Nabu.IntegrationTests.Guides;
using Nabu.IntegrationTests.Infrastructure;

namespace Nabu.IntegrationTests.Localization;

/// <summary>
/// L10N-06 (ADR 0029): an email is written in its recipient's culture and time zone, whatever the language of the
/// request that sent it. Someone invited has no account yet, so an invitation follows the inviter's profile.
/// </summary>
public sealed class EmailCultureTests(SqlServerFixture sql)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_invitation_gives_its_expiry_in_the_inviters_culture_and_time_zone()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true };
        var ownerId = await factory.CreateOwnerOfNewWorkspaceAsync("olive@example.com", "Acme");
        await SetProfileAsync(factory, "olive@example.com", "de-DE", "Europe/Berlin");
        var workspaceId = await factory.WorkspaceIdAsync("Acme");

        DateTime expiresUtc;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<WorkspaceService>().InviteAsync(workspaceId, ownerId, "nia@example.com", WorkspaceRole.Editor, Ct))
                .Succeeded.Should().BeTrue();
            expiresUtc = await scope.ServiceProvider.GetRequiredService<NabuDbContext>().Invitations
                .Where(i => i.Email == "nia@example.com").Select(i => i.ExpiresUtc).SingleAsync(Ct);
        }

        await factory.RunJobsAsync();

        var berlin = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(expiresUtc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));
        var german = CultureInfo.GetCultureInfo("de-DE");
        factory.Outbox.To("nia@example.com").TextBody.Should()
            .Contain($"This invitation expires on {berlin.ToString("D", german)} at {berlin.ToString("t", german)} (Europe/Berlin).");
    }

    [Fact]
    public async Task A_reset_email_follows_the_recipients_profile_not_the_language_of_the_request()
    {
        await using var factory = new NabuAppFactory(sql.NewDatabaseConnectionString()) { CaptureEmail = true }.WithPseudoLocale();
        await factory.CreateOwnerOfNewWorkspaceAsync("olive@example.com", "Acme");
        using var browser = new TestBrowser(factory).InPseudoLocale();

        await browser.OpenAsync("/Account/ForgotPassword");
        await browser.SubmitAndFollowAsync("main form", new Dictionary<string, string?> { ["Email"] = "olive@example.com" });
        browser.Messages().Should().Contain(PseudoLocalization.Open.ToString(), "the page answers in the language the request asked for");
        await factory.RunJobsAsync();

        var message = factory.Outbox.To("olive@example.com");
        message.Subject.Should().Be("Reset your Nabu password", "Olive's profile is in English (en-GB)");
        message.TextBody.Should().NotContain(PseudoLocalization.Open.ToString());
    }

    private static async Task SetProfileAsync(NabuAppFactory factory, string email, string culture, string timeZone)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NabuUser>>();
        var user = await users.FindByEmailAsync(email);
        user.Should().NotBeNull();
        user!.Culture = culture;
        user.TimeZone = timeZone;
        (await users.UpdateAsync(user)).Succeeded.Should().BeTrue();
    }
}
