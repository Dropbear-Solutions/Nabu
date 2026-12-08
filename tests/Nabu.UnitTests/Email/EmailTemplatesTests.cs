using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;
using Nabu.Core.Email;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Email;
using Nabu.Infrastructure.Localization;

namespace Nabu.UnitTests.Email;

public sealed partial class EmailTemplatesTests
{
    private static readonly IStringLocalizer English = new NeutralStringLocalizer();
    private static readonly Uri AcceptUrl = new("https://nabu.test/Invitations/Accept?token=abc");
    private static readonly DateTime ExpiresUtc = new(2026, 12, 13, 9, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void Dynamic_values_are_html_encoded()
    {
        var message = EmailTemplates.Render(
            English, "a@example.com", "Subject", "<script>alert(1)</script>", ["Tom & \"Jerry\""], ("Open <b>", new Uri("https://nabu.test/x?a=1&b=2")));

        message.HtmlBody.Should().NotContain("<script>").And.Contain("&lt;script&gt;");
        message.HtmlBody.Should().Contain("Tom &amp; &quot;Jerry&quot;");
        message.HtmlBody.Should().Contain("href=\"https://nabu.test/x?a=1&amp;b=2\"");
        message.TextBody.Should().Contain("https://nabu.test/x?a=1&b=2");
    }

    [Fact]
    public void Invitations_encode_names_and_link_to_the_accept_page()
    {
        var message = Rendered("en-GB", () => EmailTemplates.Invitation(English, "new@example.com", "Eve <script>", "<b>Acme</b>", WorkspaceRole.Admin, AcceptUrl, ExpiresUtc, "UTC"));

        message.Subject.Should().Be("Eve <script> invited you to <b>Acme</b> on Nabu");
        message.HtmlBody.Should().NotContain("<script>").And.NotContain("<b>Acme</b>").And.Contain("&lt;b&gt;Acme&lt;/b&gt;");
        message.TextBody.Should().Contain("as an Admin").And.Contain("https://nabu.test/Invitations/Accept?token=abc").And.Contain("13 December 2026 at 09:30 (UTC).");
    }

    [Theory]
    [InlineData("de-DE", "Europe/Berlin", 10, "Europe/Berlin", "Dezember")]
    [InlineData("en-GB", "America/New_York", 4, "America/New York", "December")]
    [InlineData("en-GB", "Not/A_Zone", 9, "UTC", "December")]
    public void Invitations_give_the_expiry_in_the_culture_and_time_zone_they_are_written_in(string culture, string timeZone, int localHour, string zoneName, string month)
    {
        // L10N-06: 09:30 UTC is 10:30 in Berlin in December and 04:30 in New York; an unknown zone falls back to UTC.
        // Date and time are in the culture's own formats (the exact patterns depend on the ICU version), and the zone is named.
        var local = new DateTime(2026, 12, 13, localHour, 30, 0);
        var format = CultureInfo.GetCultureInfo(culture);

        var message = Rendered(culture, () => EmailTemplates.Invitation(English, "new@example.com", "Eve", "Acme", WorkspaceRole.Viewer, AcceptUrl, ExpiresUtc, timeZone));

        message.TextBody.Should().Contain("as a Viewer").And.Contain(month)
            .And.Contain($"This invitation expires on {local.ToString("D", format)} at {local.ToString("t", format)} ({zoneName}).");
    }

    [Fact]
    public void Every_sentence_of_every_email_comes_from_the_localiser()
    {
        var wrapping = new WrappingLocalizer();
        var reset = new Uri("https://nabu.test/Account/ForgotPassword");
        EmailMessage[] messages =
        [
            EmailTemplates.TestEmail(wrapping, "a@example.com", "Smtp"),
            EmailTemplates.Invitation(wrapping, "a@example.com", "Eve", "Acme", WorkspaceRole.Owner, AcceptUrl, ExpiresUtc, "Europe/London"),
            EmailTemplates.ConfirmEmail(wrapping, "a@example.com", "Eve", AcceptUrl),
            EmailTemplates.PasswordReset(wrapping, "a@example.com", AcceptUrl),
            EmailTemplates.AccountAlreadyExists(wrapping, "a@example.com", AcceptUrl, reset),
        ];

        foreach (var message in messages)
        {
            // Left once the localised text, the links and the HTML skeleton are taken away: nothing but punctuation.
            var html = Regex.Replace(Regex.Replace(message.HtmlBody, "<[^>]+>", " "), @"https://\S+", " ");
            var text = Regex.Replace(message.TextBody, @"https://\S+", " ");
            foreach (var rest in new[] { Wrapped().Replace(message.Subject, " "), Wrapped().Replace(html, " "), Wrapped().Replace(text, " ") })
            {
                rest.Should().NotMatchRegex("[A-Za-z]{2,}", $"every sentence of \"{message.Subject}\" is localised");
            }
        }
    }

    private static EmailMessage Rendered(string culture, Func<EmailMessage> render)
    {
        using (CultureScope.For(culture))
        {
            return render();
        }
    }

    [GeneratedRegex(@"⟦[^⟧]*⟧")]
    private static partial Regex Wrapped();

    /// <summary>Wraps every string in ⟦ ⟧, so text that did not come from the localiser stands out.</summary>
    private sealed class WrappingLocalizer : IStringLocalizer
    {
        public LocalizedString this[string name] => new(name, $"⟦{name}⟧");

        public LocalizedString this[string name, params object[] arguments] =>
            new(name, $"⟦{string.Format(CultureInfo.CurrentCulture, name, arguments)}⟧");

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
