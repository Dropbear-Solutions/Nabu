using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Jobs;
using Nabu.Web.Configuration;
using Nabu.Web.HoneyTraps;

namespace Nabu.UnitTests.HoneyTraps;

/// <summary>SEC-20 (ADR 0091): the settings, whom a trap blocks and who is let off, and what a request says of its visitor.</summary>
public sealed class HoneyTrapRulesTests
{
    private static readonly Guid Ada = Guid.NewGuid();

    [Fact]
    public void Switched_off_nothing_is_set_and_no_setting_matters()
    {
        var options = new HoneyTrapOptions { NeverBlockAddresses = ["nonsense"], Alerts = { To = "nobody" }, Cloudflare = { Enabled = true } };

        options.Enabled.Should().BeFalse("honey traps are off unless the operator turns them on");
        Failures(options).Should().BeEmpty();
        var rules = new HoneyTrapRules(Options.Create(options));
        Enum.GetValues<HoneyTrapKind>().Should().OnlyContain(trap => !rules.IsSet(trap));
        rules.IsDecoyAddress("/.env").Should().BeFalse();
    }

    [Fact]
    public void Switched_on_it_needs_only_an_address_for_the_alerts()
    {
        Failures(new HoneyTrapOptions { Enabled = true }).Should().ContainSingle().Which.Should().Contain("HoneyTraps:Alerts:To");
        Failures(On()).Should().BeEmpty();
        On(o => o.Alerts.To = "security@example.com; ops@example.com").Alerts.Recipients.Should().Equal("security@example.com", "ops@example.com");
    }

    [Theory]
    [InlineData("AddressBlockDuration", "00:00:05")]
    [InlineData("RetentionDays", "0")]
    [InlineData("NeverBlockAddresses:0", "office")]
    [InlineData("NeverBlockUsers:0", "ada")]
    [InlineData("DecoyAddresses:Paths", "/*")]
    [InlineData("DecoyAccounts:Emails:0", "admin")]
    [InlineData("DecoyTokens:Tokens:0", "secret-value")]
    [InlineData("Alerts:To", "security")]
    [InlineData("Alerts:Prefix", "[ALERT]\r\nBcc: everyone@example.com")]
    [InlineData("Alerts:MaxPerHour", "0")]
    public void A_setting_that_cannot_work_is_named(string setting, string value)
    {
        var options = On(o =>
        {
            switch (setting)
            {
                case "AddressBlockDuration": o.AddressBlockDuration = TimeSpan.Parse(value, null); break;
                case "RetentionDays": o.RetentionDays = 0; break;
                case "NeverBlockAddresses:0": o.NeverBlockAddresses = [value]; break;
                case "NeverBlockUsers:0": o.NeverBlockUsers = [value]; break;
                case "DecoyAddresses:Paths": o.DecoyAddresses.Paths = [value]; break;
                case "DecoyAccounts:Emails:0": o.DecoyAccounts.Emails = [value]; break;
                case "DecoyTokens:Tokens:0": o.DecoyTokens.Tokens = [value]; break;
                case "Alerts:To": o.Alerts.To = value; break;
                case "Alerts:Prefix": o.Alerts.Prefix = value; break;
                default: o.Alerts.MaxPerHour = 0; break;
            }
        });

        var failure = Failures(options).Should().ContainSingle().Subject;
        failure.Should().Contain("HoneyTraps:" + setting.Replace(":0", string.Empty, StringComparison.Ordinal));
        if (setting.StartsWith("DecoyTokens", StringComparison.Ordinal))
        {
            failure.Should().NotContain(value, "someone may have put a real token there");
        }
    }

    [Fact]
    public void Cloudflare_needs_an_account_and_a_token()
    {
        Failures(On(o => o.Cloudflare.Enabled = true)).Should().HaveCount(2)
            .And.Contain(f => f.Contains("AccountId")).And.Contain(f => f.Contains("HoneyTraps__Cloudflare__ApiToken"));
        Failures(On(o => o.Cloudflare = new HoneyTrapCloudflareOptions { Enabled = true, AccountId = new string('a', 32), ApiToken = "t", ApiBaseUrl = "http://api.example.com/" }))
            .Should().ContainSingle().Which.Should().Contain("ApiBaseUrl");
        Failures(On(o => o.Cloudflare = new HoneyTrapCloudflareOptions { Enabled = true, AccountId = new string('a', 32), ApiToken = "t" })).Should().BeEmpty();
    }

    [Theory]
    [InlineData(HoneyTrapBlock.UserOrAddress, true, true, false)]
    [InlineData(HoneyTrapBlock.UserOrAddress, false, false, true)]
    [InlineData(HoneyTrapBlock.Both, true, true, true)]
    [InlineData(HoneyTrapBlock.Both, false, false, true)]
    [InlineData(HoneyTrapBlock.User, true, true, false)]
    [InlineData(HoneyTrapBlock.User, false, false, false)]
    [InlineData(HoneyTrapBlock.Address, true, false, true)]
    [InlineData(HoneyTrapBlock.Address, false, false, true)]
    [InlineData(HoneyTrapBlock.None, true, false, false)]
    public void Whom_a_trap_blocks(HoneyTrapBlock block, bool signedIn, bool user, bool address)
    {
        var visit = Visit("203.0.113.7") with { UserId = signedIn ? Ada : null };

        var (outcome, restraint) = HoneyTrapService.Decide(visit, block, signedIn ? "ada@example.com" : null, Rules());

        outcome.Should().Be(new HoneyTrapOutcome(user, address));
        restraint.Should().Be(outcome.Blocked ? HoneyTrapRestraint.None : block == HoneyTrapBlock.None ? HoneyTrapRestraint.AlertOnly : HoneyTrapRestraint.NobodyKnown);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.18.0.4")]
    [InlineData("192.168.1.20")]
    [InlineData("100.100.1.1")]
    [InlineData("169.254.1.1")]
    [InlineData("::ffff:10.1.2.3")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    public void An_address_that_is_not_one_visitors_is_never_blocked(string address)
    {
        var (outcome, restraint) = HoneyTrapService.Decide(Visit(address), HoneyTrapBlock.Both, null, Rules());

        outcome.Blocked.Should().BeFalse("it is most likely a proxy's, and everybody would be shut out");
        restraint.Should().Be(HoneyTrapRestraint.LocalAddress);
    }

    [Fact]
    public void A_trusted_proxys_address_is_never_blocked_even_a_public_one()
    {
        var (outcome, restraint) = HoneyTrapService.Decide(Visit("203.0.113.7") with { FromProxy = true }, HoneyTrapBlock.Address, null, Rules());

        outcome.Blocked.Should().BeFalse();
        restraint.Should().Be(HoneyTrapRestraint.LocalAddress);
    }

    [Fact]
    public void Those_the_operator_lists_are_never_blocked()
    {
        var rules = Rules(o =>
        {
            o.NeverBlockAddresses = ["198.51.100.0/24", "203.0.113.9", "2001:db8:1::/48"];
            o.NeverBlockUsers = ["Olive@Example.com"];
        });

        foreach (var address in new[] { "198.51.100.77", "203.0.113.9", "::ffff:203.0.113.9", "2001:db8:1:2::3" })
        {
            HoneyTrapService.Decide(Visit(address), HoneyTrapBlock.UserOrAddress, null, rules).Should().Be((HoneyTrapOutcome.Nobody, HoneyTrapRestraint.NeverBlocked));
        }

        HoneyTrapService.Decide(Visit("203.0.113.8"), HoneyTrapBlock.UserOrAddress, null, rules).Outcome.AddressBlocked.Should().BeTrue();

        // Nor the address they come from: they would be shut out all the same.
        HoneyTrapService.Decide(Visit("203.0.113.8") with { UserId = Ada }, HoneyTrapBlock.Both, "olive@example.com", rules).Should().Be((HoneyTrapOutcome.Nobody, HoneyTrapRestraint.NeverBlocked));

        // Someone else from the office is blocked; the office is not.
        HoneyTrapService.Decide(Visit("198.51.100.77") with { UserId = Ada }, HoneyTrapBlock.Both, "ada@example.com", rules)
            .Should().Be((new HoneyTrapOutcome(UserBlocked: true, AddressBlocked: false), HoneyTrapRestraint.NeverBlocked));
    }

    [Fact]
    public void Nobody_is_blocked_for_following_a_link()
    {
        HoneyTrapService.Decide(Visit("203.0.113.7") with { UserId = Ada, FollowedLink = true }, HoneyTrapBlock.Both, "ada@example.com", Rules())
            .Should().Be((HoneyTrapOutcome.Nobody, HoneyTrapRestraint.FollowedLink));
    }

    [Fact]
    public void Traps_that_need_bait_are_set_once_there_is_some()
    {
        var none = Rules();
        none.IsSet(HoneyTrapKind.DecoyAddress).Should().BeTrue();
        none.IsSet(HoneyTrapKind.HiddenLink).Should().BeTrue();
        none.IsSet(HoneyTrapKind.HiddenField).Should().BeTrue();
        none.IsSet(HoneyTrapKind.DecoyAccount).Should().BeFalse();
        none.IsSet(HoneyTrapKind.DecoyToken).Should().BeFalse();
        none.IsSet(HoneyTrapKind.DecoyGuide).Should().BeFalse();

        var token = ApiTokenSecret.Create(ApiTokenKind.WorkspaceKey).Token;
        var guide = Guid.NewGuid();
        var planted = Rules(o =>
        {
            o.DecoyAccounts.Emails = ["Backup-Admin@example.com "];
            o.DecoyTokens.Tokens = [token];
            o.DecoyGuides.Ids = [guide];
            o.HiddenLink.Enabled = false;
        });
        planted.IsDecoyAccount(" backup-admin@EXAMPLE.com").Should().BeTrue();
        planted.IsDecoyAccount("admin@example.com").Should().BeFalse();
        planted.IsDecoyToken(token).Should().BeTrue();
        planted.IsDecoyToken(ApiTokenSecret.Create(ApiTokenKind.WorkspaceKey).Token).Should().BeFalse();
        planted.IsDecoyGuide(guide).Should().BeTrue();
        planted.IsSet(HoneyTrapKind.HiddenLink).Should().BeFalse("each trap has a switch of its own");
    }

    [Fact]
    public void A_trap_can_block_someone_else_than_the_rest()
    {
        var options = On(o =>
        {
            o.Block = HoneyTrapBlock.Both;
            o.HiddenField.Block = HoneyTrapBlock.None;
        });

        options.BlockOf(HoneyTrapKind.HiddenField).Should().Be(HoneyTrapBlock.None);
        options.BlockOf(HoneyTrapKind.DecoyAddress).Should().Be(HoneyTrapBlock.Both);
    }

    [Theory]
    [InlineData(null, null, null, VisitOrigin.Own)] // a program, or a browser from before Fetch Metadata
    [InlineData("none", "document", null, VisitOrigin.Own)] // typed
    [InlineData("same-origin", "empty", null, VisitOrigin.Own)] // fetch() in the console
    [InlineData("same-origin", "document", null, VisitOrigin.FollowedLink)] // a link someone wrote in a guide
    [InlineData("cross-site", "document", null, VisitOrigin.FollowedLink)]
    [InlineData("same-site", "document", null, VisitOrigin.FollowedLink)]
    [InlineData("cross-site", "image", null, VisitOrigin.Unknowing)] // <img src="https://nabu.example.com/.env">
    [InlineData("cross-site", "iframe", null, VisitOrigin.Unknowing)]
    [InlineData("cross-site", "empty", null, VisitOrigin.Unknowing)]
    [InlineData("same-origin", "empty", "prefetch", VisitOrigin.Unknowing)] // a browser, or an add-on, that loads links ahead
    [InlineData("none", "document", "prefetch;prerender", VisitOrigin.Unknowing)]
    public void Whose_doing_a_request_is(string? site, string? destination, string? purpose, VisitOrigin expected)
    {
        var request = new DefaultHttpContext().Request;
        if (site is not null)
        {
            request.Headers["Sec-Fetch-Site"] = site;
            request.Headers["Sec-Fetch-Dest"] = destination;
            request.Headers["Sec-Purpose"] = purpose;
        }

        HoneyTrapVisits.OriginOf(request).Should().Be(expected);
    }

    [Fact]
    public void Cloudflares_headers_are_only_believed_behind_Cloudflare()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["CF-IPCountry"] = "NL";
        context.Request.Headers["CF-Ray"] = "8f1c2d3e4f5a6b7c-AMS";
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:198.51.100.2");
        var forwarded = new ForwardedHeadersOptions();
        forwarded.KnownIPNetworks.Clear();
        forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("198.51.100.0/29"));

        var behind = new HoneyTrapVisits(Options.Create(forwarded), Options.Create(new ProxyOptions { Mode = ProxyMode.Cloudflare })).From(context, HoneyTrapKind.DecoyAddress, "/.env");
        behind.Country.Should().Be("NL");
        behind.RayId.Should().Be("8f1c2d3e4f5a6b7c-AMS");
        behind.FromProxy.Should().BeTrue("the proxy did not say who the visitor is");

        var direct = new HoneyTrapVisits(Options.Create(new ForwardedHeadersOptions()), Options.Create(new ProxyOptions())).From(context, HoneyTrapKind.DecoyAddress, "/.env");
        direct.Country.Should().BeNull("anyone can send such a header");
        direct.RayId.Should().BeNull();
    }

    [Fact]
    public void The_housekeeping_knows_a_waiting_job_that_compares_Cloudflares_list()
    {
        JsonSerializer.Serialize(new HoneyTrapFollowUpJob(ListChanged: true), JobSerializer.Options).Should().Contain(HoneyTrapFollowUpJob.ComparesList);
        JsonSerializer.Serialize(new HoneyTrapFollowUpJob(), JobSerializer.Options).Should().NotContain(HoneyTrapFollowUpJob.ComparesList);
    }

    private static HoneyTrapVisit Visit(string address) => new(HoneyTrapKind.DecoyAddress, "/.env") { Address = IPAddress.Parse(address) };

    private static HoneyTrapOptions On(Action<HoneyTrapOptions>? change = null)
    {
        var options = new HoneyTrapOptions { Enabled = true, Alerts = { To = "security@example.com" } };
        change?.Invoke(options);
        return options;
    }

    private static HoneyTrapRules Rules(Action<HoneyTrapOptions>? change = null) => new(Options.Create(On(change)));

    private static IReadOnlyList<string> Failures(HoneyTrapOptions options) => [.. new HoneyTrapOptionsValidator().Validate(null, options).Failures ?? []];
}
