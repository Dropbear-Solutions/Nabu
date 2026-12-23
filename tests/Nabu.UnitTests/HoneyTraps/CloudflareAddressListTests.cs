using System.Net;
using Microsoft.Extensions.Options;
using Nabu.Core.HoneyTraps;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.HoneyTraps;
using Nabu.IntegrationTests.Infrastructure;
using NSubstitute;

namespace Nabu.UnitTests.HoneyTraps;

/// <summary>SEC-20 (ADR 0091): the blocked addresses as an IP list in Cloudflare Zero Trust.</summary>
public sealed class CloudflareAddressListTests : IDisposable
{
    private const string ListName = "Nabu blocked addresses";
    private const string Mine = "Nabu at nabu.example.com: honey trap";

    private readonly FakeCloudflare _cloudflare = new();
    private readonly HoneyTrapOptions _options = new() { Cloudflare = { Enabled = true, AccountId = FakeCloudflare.AccountId, ApiToken = FakeCloudflare.Token } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _cloudflare.Dispose();

    [Fact]
    public async Task The_list_is_made_once_and_holds_what_is_blocked()
    {
        var sync = await List().SyncAsync([Address("203.0.113.7", new DateTime(2026, 12, 29, 9, 30, 0, DateTimeKind.Utc)), Address("2001:db8:1:2::9")], Ct);

        sync.Listed.Should().HaveCount(2);
        sync.Refusal.Should().BeNull();
        var list = _cloudflare.Lists.Should().ContainSingle().Subject;
        list.Name.Should().Be(ListName);
        list.Type.Should().Be("IP");
        list.Items.Should().BeEquivalentTo([
            new FakeListItem("203.0.113.7", Mine + ", until 2026-12-29 09:30 UTC"),
            new FakeListItem("2001:db8:1:2::/64", Mine)]);

        var changes = Changes();
        await List().SyncAsync([Address("203.0.113.7"), Address("2001:db8:1:2::9")], Ct);
        _cloudflare.Lists.Should().ContainSingle();
        Changes().Should().Be(changes, "nothing had changed");
    }

    /// <summary>One entry that is refused has Cloudflare refuse the whole request, and its documentation promises no IPv6.</summary>
    [Fact]
    public async Task IPv6_networks_that_Cloudflare_refuses_do_not_keep_the_other_addresses_off_the_list()
    {
        _cloudflare.TakesIPv6 = false;

        var sync = await List().SyncAsync([Address("2001:db8:1:2::9"), Address("203.0.113.7"), Address("203.0.113.8")], Ct);

        _cloudflare.On(ListName).Should().BeEquivalentTo("203.0.113.7", "203.0.113.8");
        sync.Listed.Select(n => n.ToString()).Should().BeEquivalentTo("203.0.113.7", "203.0.113.8");
        sync.Refusal!.Message.Should().StartWith("Cloudflare answered HTTP 400 (2026: Not an IP address)");
    }

    [Fact]
    public async Task Only_this_servers_own_entries_are_taken_off()
    {
        _cloudflare.Add(ListName, "IP",
            new FakeListItem("203.0.113.1", Mine),
            new FakeListItem("203.0.113.2/32", Mine + ", until 2026-12-01 09:00 UTC"),
            new FakeListItem("203.0.113.3", "added by hand"),
            new FakeListItem("203.0.113.4", null),
            new FakeListItem("198.51.100.0/24", "a whole range, by hand"),
            new FakeListItem("203.0.113.5", "Nabu at other.example.com: honey trap"));

        var sync = await List().SyncAsync([Address("203.0.113.2"), Address("203.0.113.3")], Ct);

        _cloudflare.On(ListName).Should().BeEquivalentTo("203.0.113.2/32", "203.0.113.3", "203.0.113.4", "198.51.100.0/24", "203.0.113.5");
        sync.Listed.Select(n => n.ToString()).Should().BeEquivalentTo("203.0.113.2", "203.0.113.3");

        (await List().SyncAsync([], Ct)).Listed.Should().BeEmpty();
        _cloudflare.On(ListName).Should().BeEquivalentTo("203.0.113.3", "203.0.113.4", "198.51.100.0/24", "203.0.113.5");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_page_of_a_long_list_is_read(bool nested)
    {
        _cloudflare.PageLimit = 3;
        _cloudflare.NestsItems = nested;
        _cloudflare.Add(ListName, "IP", [.. Enumerable.Range(1, 10).Select(i => new FakeListItem($"203.0.113.{i}", Mine))]);

        await List().SyncAsync([.. Enumerable.Range(1, 9).Select(i => Address($"203.0.113.{i}"))], Ct);

        _cloudflare.On(ListName).Should().HaveCount(9, "an entry that was not read would be sent again, and refused as a duplicate").And.NotContain("203.0.113.10");
    }

    [Fact]
    public async Task A_full_list_keeps_the_latest()
    {
        _options.Cloudflare.MaxEntries = 3;
        _cloudflare.Add(ListName, "IP", new FakeListItem("198.51.100.1", "by hand"), new FakeListItem("203.0.113.1", Mine), new FakeListItem("203.0.113.2", Mine));

        // The latest first, as they are given.
        var sync = await List().SyncAsync([Address("203.0.113.3"), Address("203.0.113.2"), Address("203.0.113.1")], Ct);

        _cloudflare.On(ListName).Should().BeEquivalentTo("198.51.100.1", "203.0.113.2", "203.0.113.3");
        sync.Listed.Select(n => n.ToString()).Should().BeEquivalentTo("203.0.113.2", "203.0.113.3");
    }

    [Fact]
    public async Task A_refusal_says_what_to_check_and_never_the_token()
    {
        _options.Cloudflare.ApiToken = "wrong-token-sentinel";

        var refused = await FluentActions.Awaiting(() => List().SyncAsync([], Ct)).Should().ThrowAsync<CloudflareException>();

        refused.Which.Message.Should().Be(
            "Cloudflare answered HTTP 403 (10000: Authentication error). Check that HoneyTraps:Cloudflare:ApiToken is still valid and has the account permission Zero Trust: Edit.");
        refused.Which.ToString().Should().NotContain("sentinel");

        _options.Cloudflare.ApiToken = FakeCloudflare.Token;
        _options.Cloudflare.AccountId = new string('f', 32);
        (await FluentActions.Awaiting(() => List().TestAsync(Ct)).Should().ThrowAsync<CloudflareException>()).Which.Message.Should().Contain("HoneyTraps:Cloudflare:AccountId");
    }

    [Fact]
    public async Task A_list_of_another_kind_is_left_alone()
    {
        _cloudflare.Add(ListName, "SERIAL");

        (await FluentActions.Awaiting(() => List().SyncAsync([Address("203.0.113.7")], Ct)).Should().ThrowAsync<CloudflareException>()).Which.Message.Should().Contain("of the type SERIAL");
        _cloudflare.Lists.Should().ContainSingle();
    }

    [Fact]
    public async Task An_unreachable_Cloudflare_is_a_refusal_like_any_other()
    {
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new Unreachable()));

        (await FluentActions.Awaiting(() => List(clients).SyncAsync([], Ct)).Should().ThrowAsync<CloudflareException>()).Which.Message.Should().Contain("could not be reached");
    }

    [Fact]
    public async Task The_operators_test_changes_the_list_for_a_moment_and_counts_the_entries()
    {
        _cloudflare.Add(ListName, "IP", new FakeListItem("198.51.100.1", "by hand"), new FakeListItem("203.0.113.1", Mine));

        (await List().TestAsync(Ct)).Should().Be(new CloudflareListSummary(ListName, Entries: 2, EntriesOfThisServer: 1, RefusesIPv6: null));
        Changes().Should().Be(4, "an IPv4 address and an IPv6 network that nobody has went on it and came off again");
        _cloudflare.On(ListName).Should().BeEquivalentTo("198.51.100.1", "203.0.113.1");

        _cloudflare.TakesIPv6 = false;
        (await List().TestAsync(Ct)).RefusesIPv6.Should().StartWith("Cloudflare answered HTTP 400");

        // A full list would refuse the test, not the settings.
        _options.Cloudflare.MaxEntries = 2;
        var changes = Changes();
        (await List().TestAsync(Ct)).Entries.Should().Be(2);
        Changes().Should().Be(changes);
    }

    /// <summary>It would show the list as if all were well, and then fail at the first attack.</summary>
    [Fact]
    public async Task The_operators_test_finds_a_token_that_may_only_read()
    {
        _cloudflare.Add(ListName);
        _cloudflare.ReadOnly = true;

        (await FluentActions.Awaiting(() => List().TestAsync(Ct)).Should().ThrowAsync<CloudflareException>()).Which.Message.Should().Contain("has the account permission Zero Trust: Edit");
    }

    private int Changes() => _cloudflare.Requests.Count(r => r.StartsWith("PATCH", StringComparison.Ordinal));

    private static AddressToList Address(string address, DateTime? until = null) => new(VisitorNetwork.Of(IPAddress.Parse(address)), until);

    private CloudflareAddressList List(IHttpClientFactory? clients = null)
    {
        if (clients is null)
        {
            clients = Substitute.For<IHttpClientFactory>();
            clients.CreateClient(CloudflareAddressList.ClientName).Returns(_ => new HttpClient(_cloudflare, disposeHandler: false));
        }

        return new CloudflareAddressList(clients, Options.Create(_options), new PublicUrls(Options.Create(new PublicUrlOptions { PublicBaseUrl = "https://nabu.example.com" })));
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused");
    }
}
