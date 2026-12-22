using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;
using Nabu.Core.Email;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Localization;

namespace Nabu.UnitTests.HoneyTraps;

/// <summary>SEC-20 (ADR 0091): what the alerts say, and what an attacker cannot make them say.</summary>
public sealed partial class HoneyTrapEmailsTests
{
    private static readonly IStringLocalizer English = new NeutralStringLocalizer();
    private static readonly Uri Page = new("https://nabu.example.com/w/acme/honeytraps");
    private static readonly HoneyTrapEnvelope Envelope = new("security@example.com", "[ALERT]", "nabu.example.com", null, Page);

    [Fact]
    public void The_subject_and_the_signature_start_with_the_prefix()
    {
        var message = Rendered(() => HoneyTrapEmails.Triggered(English, Envelope, Report()));

        message.To.Should().Be("security@example.com");
        message.Subject.Should().Be("[ALERT] Honey trap triggered by 203.0.113.7: address blocked");
        message.TextBody.ReplaceLineEndings("\n").Should().Contain("\n-- \n[ALERT] Nabu at nabu.example.com\n", "the signature, which mail apps find by the two dashes, does too");
        message.HtmlBody.Should().Contain("[ALERT] Nabu at nabu.example.com");

        var other = Rendered(() => HoneyTrapEmails.Triggered(English, Envelope with { Prefix = "SECURITY:" }, Report()));
        other.Subject.Should().StartWith("SECURITY: Honey trap");
        other.TextBody.Should().Contain("\nSECURITY: Nabu at nabu.example.com").And.NotContain("[ALERT]");

        Rendered(() => HoneyTrapEmails.Triggered(English, Envelope with { Prefix = "" }, Report())).Subject.Should().StartWith("Honey trap triggered");
    }

    [Fact]
    public void An_alert_says_what_was_triggered_by_whom_from_where_and_who_is_blocked()
    {
        var incident = Incident();
        incident.UserId = Guid.NewGuid();
        incident.UserBlocked = true;
        var message = Rendered(() => HoneyTrapEmails.Triggered(English, Envelope, Report(incident) with { UserName = "Ada Admin", UserEmail = "ada@example.com" }));

        message.Subject.Should().Be("[ALERT] Honey trap triggered by ada@example.com: account and address blocked");
        message.TextBody.Should()
            .Contain("Honey trap: Decoy address")
            .And.Contain("What: GET /.env")
            .And.Contain("Who: Ada Admin (ada@example.com)")
            .And.Contain("IP address: 203.0.113.7")
            .And.Contain("Country: NL")
            .And.Contain($"When: {Day(22)} at {Clock} (UTC)")
            .And.Contain("Browser or program: curl/8.5.0")
            .And.Contain("Cloudflare Ray ID: 8f1c2d3e4f5a6b7c-AMS")
            .And.Contain("The account: Blocked until someone lets it back in.")
            .And.Contain($"The address, in Nabu: 203.0.113.7 is blocked until {Day(29)} at {Clock} (UTC).")
            .And.Contain("The address, at Cloudflare: It is on the list.")
            .And.Contain("docker compose exec web nabu honey-traps unblock ada@example.com")
            .And.Contain("docker compose exec web nabu honey-traps unblock 203.0.113.7")
            .And.Contain(Page.AbsoluteUri);
    }

    [Fact]
    public void With_nobody_signed_in_it_names_the_accounts_seen_at_the_address()
    {
        var message = Rendered(() => HoneyTrapEmails.Triggered(English, Envelope, Report() with { SeenAtAddress = ["Olive Owner (olive@example.com)"] }));

        message.TextBody.Should().Contain("Who: Nobody was signed in").And.Contain("Accounts seen at this address: Olive Owner (olive@example.com)");
    }

    /// <summary>People choose their own display name, and an attacker may be one of them.</summary>
    [Theory]
    [InlineData("J.R. Example", "J.R. Example (jr@example.com)")]
    [InlineData("Reset at www.evil.example", "Reset at www[.]evil[.]example (jr@example.com)")]
    [InlineData("https://evil.example/login", "https[:]//evil[.]example/login (jr@example.com)")]
    public void A_display_name_is_no_link(string displayName, string shown)
    {
        HoneyTrapEmails.Person(displayName, "jr@example.com").Should().Be(shown);

        var incident = Incident();
        incident.UserId = Guid.NewGuid();
        var message = Rendered(() => HoneyTrapEmails.Triggered(English, Envelope, Report(incident) with { UserName = displayName, UserEmail = "jr@example.com" }));
        message.TextBody.Should().Contain("Who: " + shown);
    }

    [Fact]
    public void An_alert_that_blocked_nobody_says_why()
    {
        var incident = Incident();
        incident.AddressBlocked = false;
        incident.Restraint = HoneyTrapRestraint.FollowedLink;
        var message = Rendered(() => HoneyTrapEmails.Triggered(English, Envelope, Report(incident)));

        message.Subject.Should().EndWith("nobody blocked");
        message.TextBody.Should().Contain("Blocked: Nobody").And.Contain("Why: A link on some page led them there").And.NotContain("honey-traps unblock");
    }

    /// <summary>The attacker writes the address, the browser's name and the page: none may become a link, or markup.</summary>
    [Fact]
    public void Nothing_the_visitor_sent_can_be_clicked()
    {
        var incident = Incident();
        incident.What = "/wp-content/ Your account expires, see https://evil.example/login or www.evil.example <b>now</b>";
        incident.UserAgent = "Bot/1.0 (+http://evil.example/bot)";
        incident.Referrer = "https://evil.example/page";
        var message = Rendered(() => HoneyTrapEmails.Triggered(English, Envelope, Report(incident)));

        foreach (var body in new[] { message.HtmlBody, message.TextBody })
        {
            body.Should().NotContain("://evil").And.NotContain("evil.example").And.Contain("evil[.]example");
        }

        message.HtmlBody.Should().NotContain("<b>now").And.Contain("&lt;b&gt;now");
        Link().Matches(message.HtmlBody).Select(m => m.Groups[1].Value).Should().OnlyContain(href => href == Page.AbsoluteUri);
        message.HtmlBody.Should().NotContain("nabu.example.com/.env", "clicking the bait would trigger the trap");
    }

    [Theory]
    [InlineData("/wp-login.php", "/wp-login.php")]
    [InlineData("GET /.env", "GET /.env")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0) Chrome/131.0.0.0", "Mozilla/5.0 (Windows NT 10.0) Chrome/131.0.0.0")]
    [InlineData("/x/http://evil.example", "/x/http[:]//evil[.]example")]
    public void Ordinary_values_stay_readable(string sent, string shown) => HoneyTrapEmails.Plain(sent).Should().Be(shown);

    [Fact]
    public void A_summary_tells_of_the_alerts_that_were_held_back()
    {
        var first = Incident().OccurredUtc;
        HoneyTrapCount[] traps =
        [
            new(HoneyTrapKind.HiddenLink, 1, UsersBlocked: 1, AddressesBlocked: 0, first, first),
            new(HoneyTrapKind.DecoyAddress, 29, UsersBlocked: 0, AddressesBlocked: 29, first.AddMinutes(1), first.AddMinutes(30)),
        ];

        var message = Rendered(() => HoneyTrapEmails.Summary(English, Envelope, traps, [.. Enumerable.Range(1, 21).Select(i => $"203.0.113.{i}")]));

        message.Subject.Should().Be("[ALERT] 30 more honey traps triggered");
        message.TextBody.Should().Contain("Decoy address: 29").And.Contain("Hidden link: 1").And.Contain("Accounts blocked: 1").And.Contain("Addresses blocked: 29")
            .And.Contain("203.0.113.20 …").And.NotContain("203.0.113.21").And.Contain("[ALERT] Nabu at nabu.example.com");
    }

    [Fact]
    public void Every_sentence_comes_from_the_localiser()
    {
        var wrapping = new WrappingLocalizer();
        var incidents = Enum.GetValues<HoneyTrapKind>().SelectMany(trap => Enum.GetValues<HoneyTrapRestraint>().Select(restraint =>
        {
            var incident = Incident();
            (incident.Trap, incident.Restraint, incident.AddressBlocked) = (trap, restraint, restraint == HoneyTrapRestraint.None);
            (incident.What, incident.Method, incident.UserAgent, incident.Country, incident.RayId) = ("7", null, "7", "7", "7");
            return incident;
        })).ToList();
        EmailMessage[] messages =
        [
            .. incidents.Select(i => HoneyTrapEmails.Triggered(wrapping, Envelope, Report(i) with { Cloudflare = l => l["Not yet"] })),
            HoneyTrapEmails.Summary(wrapping, Envelope, [.. Enum.GetValues<HoneyTrapKind>().Select(trap => new HoneyTrapCount(trap, 7, 7, 7, DateTime.UnixEpoch, DateTime.UnixEpoch))], ["7"]),
            HoneyTrapEmails.Test(wrapping, Envelope, "7"),
        ];

        foreach (var message in messages)
        {
            var html = Regex.Replace(Regex.Replace(message.HtmlBody, "<[^>]+>", " "), @"https://\S+", " ");
            var text = Regex.Replace(message.TextBody, @"https://\S+", " ");
            foreach (var rest in new[] { message.Subject, html, text })
            {
                Wrapped().Replace(rest, " ").Replace("[ALERT]", " ", StringComparison.Ordinal).Replace("docker compose exec web nabu honey-traps unblock", " ", StringComparison.Ordinal)
                    .Should().NotMatchRegex("[A-Za-z]{2,}", $"every sentence of \"{message.Subject}\" is localised");
            }
        }
    }

    // The culture's own formats, whose exact patterns depend on the ICU version.
    private static string Day(int day) => new DateTime(2026, 12, day).ToString("D", CultureInfo.GetCultureInfo("en-GB"));

    private static string Clock => new DateTime(2026, 12, 22, 9, 30, 15).ToString("T", CultureInfo.GetCultureInfo("en-GB"));

    private static HoneyTrapIncident Incident() => new()
    {
        OccurredUtc = new DateTime(2026, 12, 22, 9, 30, 15, DateTimeKind.Utc),
        Trap = HoneyTrapKind.DecoyAddress,
        What = "/.env",
        Method = "GET",
        ClientIp = "203.0.113.7",
        UserAgent = "curl/8.5.0",
        Country = "NL",
        RayId = "8f1c2d3e4f5a6b7c-AMS",
        AddressBlocked = true,
    };

    private static HoneyTrapReport Report(HoneyTrapIncident? incident = null) => new(incident ?? Incident())
    {
        Network = "203.0.113.7",
        UntilUtc = new DateTime(2026, 12, 29, 9, 30, 15, DateTimeKind.Utc),
        Cloudflare = _ => "It is on the list.",
    };

    private static EmailMessage Rendered(Func<EmailMessage> render)
    {
        using (CultureScope.For("en-GB"))
        {
            return render();
        }
    }

    [GeneratedRegex("href=\"([^\"]*)\"")]
    private static partial Regex Link();

    [GeneratedRegex(@"⟦[^⟧]*⟧")]
    private static partial Regex Wrapped();

    /// <summary>Wraps every string in ⟦ ⟧, so text that did not come from the localiser stands out.</summary>
    private sealed class WrappingLocalizer : IStringLocalizer
    {
        public LocalizedString this[string name] => new(name, $"⟦{name}⟧");

        public LocalizedString this[string name, params object[] arguments] =>
            new(name, $"⟦{string.Format(CultureInfo.InvariantCulture, name, [.. arguments.Select(a => a.ToString()!.Trim('⟦', '⟧'))])}⟧");

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
