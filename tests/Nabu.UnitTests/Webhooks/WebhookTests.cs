using System.Net;
using Microsoft.Extensions.Options;
using Nabu.Core.Events;
using Nabu.Core.Permissions;
using Nabu.Core.Webhooks;
using Nabu.Infrastructure.Webhooks;
using NSubstitute;

namespace Nabu.UnitTests.Webhooks;

/// <summary>
/// EXT-03 and INT-08 (ADR 0065): what webhooks may connect to (SSRF defence), how they sign (Standard Webhooks), when
/// they try again, and which events they send.
/// </summary>
public sealed class WebhookTests
{
    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("93.184.215.14")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.1")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.1")]
    [InlineData("192.169.0.1")]
    [InlineData("198.20.0.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("64:ff9b::808:808")] // NAT64 of 8.8.8.8
    [InlineData("2002:808:808::1")] // 6to4 of 8.8.8.8
    [InlineData("::ffff:8.8.8.8")]
    public void Public_addresses_are_allowed(string address) =>
        WebhookAddresses.IsPublic(IPAddress.Parse(address)).Should().BeTrue(address);

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("100.64.0.1")] // shared address space (carrier-grade NAT)
    [InlineData("127.0.0.1")]
    [InlineData("127.1.2.3")]
    [InlineData("169.254.169.254")] // cloud metadata
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.0.0.8")]
    [InlineData("192.0.2.1")]
    [InlineData("192.88.99.1")]
    [InlineData("192.168.1.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.51.100.7")]
    [InlineData("203.0.113.9")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")] // IPv4-mapped loopback
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::127.0.0.1")] // IPv4-compatible
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456:789a::1")]
    [InlineData("ff02::1")]
    [InlineData("2001:db8::1")] // documentation
    [InlineData("2001::1")] // Teredo
    [InlineData("2001:10::1")]
    [InlineData("64:ff9b::a00:1")] // NAT64 of 10.0.0.1
    [InlineData("64:ff9b::a9fe:a9fe")] // NAT64 of the metadata address
    [InlineData("2002:a00:1::1")] // 6to4 of 10.0.0.1
    [InlineData("2002:7f00:1::1")] // 6to4 of 127.0.0.1
    public void Private_loopback_link_local_and_reserved_addresses_are_refused(string address) =>
        WebhookAddresses.IsPublic(IPAddress.Parse(address)).Should().BeFalse(address);

    [Fact]
    public void Only_hosts_the_operator_lists_may_be_on_a_private_network()
    {
        var none = Addresses();
        none.Allows("intranet.example", IPAddress.Parse("10.1.2.3")).Should().BeFalse();
        none.Allows("hooks.example.com", IPAddress.Parse("203.0.114.1")).Should().BeTrue("a public address needs no listing");

        var listed = Addresses("Intranet.Example.", "10.9.9.9", "[fd00::5]");
        listed.Allows("intranet.example", IPAddress.Parse("10.1.2.3")).Should().BeTrue("names compare without case or a final dot");
        listed.Allows("10.9.9.9", IPAddress.Parse("10.9.9.9")).Should().BeTrue();
        listed.Allows("fd00::5", IPAddress.Parse("fd00::5")).Should().BeTrue("brackets of IPv6 addresses do not matter");
        listed.Allows("other.example", IPAddress.Parse("10.1.2.3")).Should().BeFalse("another name on the same network is not listed");
        listed.Allows("evil.example", IPAddress.Parse("10.9.9.9")).Should().BeFalse("the name decides, not the address it points to");

        Addresses("*").Allows("anything.example", IPAddress.Parse("169.254.169.254")).Should().BeTrue("* opens everything");
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("fd12:3456:789a::1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("fe80::1", false)]
    [InlineData("224.0.0.1", false)]
    public void AllowPrivateNetworkTargets_opens_private_networks_but_not_loopback_or_the_metadata_service(string address, bool allowed)
    {
        var options = Substitute.For<IOptionsMonitor<WebhookOptions>>();
        options.CurrentValue.Returns(new WebhookOptions { AllowPrivateNetworkTargets = true });
        new WebhookAddresses(options).Allows("internal.example", IPAddress.Parse(address)).Should().Be(allowed, address);
        Addresses().Allows("internal.example", IPAddress.Parse(address)).Should().BeFalse("off by default");
    }

    [Fact]
    public void Signatures_match_the_standard_webhooks_example()
    {
        // The example of the Standard Webhooks specification (github.com/standard-webhooks/standard-webhooks).
        WebhookSignatures.Sign("whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", "msg_p5jXN8AQM9LWM0D4loKWxJek", 1614265330, "{\"test\": 2432232314}")
            .Should().Be("v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=");
    }

    [Fact]
    public void The_x_nabu_signature_is_the_hex_hmac_of_the_timestamp_and_body()
    {
        // EXT-03: worked out apart from Nabu, with Python's hmac module and with openssl, from the same example:
        //   python3 -c 'import base64,hmac,hashlib; print(hmac.new(base64.b64decode("MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"),
        //     b"1614265330.{\"test\": 2432232314}", hashlib.sha256).hexdigest())'
        const string key = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
        const string expected = "e96203c6de850e7dc1fde7489ef6140b402d3a5a64fe250cd2eef9830fac1cef";
        WebhookSignatures.NabuSignature([key], 1614265330, "{\"test\": 2432232314}")
            .Should().Be("t=1614265330,v1=" + expected);

        // While a new key and the old one both sign (ADR 0065), the header has a v1 for each, the current key first.
        var other = WebhookSignatures.NewSecret();
        var both = WebhookSignatures.NabuSignature([other, key], 1614265330, "{\"test\": 2432232314}").Split(',');
        both.Should().HaveCount(3);
        both[0].Should().Be("t=1614265330");
        both[1].Should().MatchRegex("^v1=[0-9a-f]{64}$").And.NotBe("v1=" + expected);
        both[2].Should().Be("v1=" + expected);
        FluentActions.Invoking(() => WebhookSignatures.NabuSignature(["not-a-key"], 1, "{}")).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void New_keys_are_random_256_bit_keys_in_the_standard_format()
    {
        var first = WebhookSignatures.NewSecret();
        var second = WebhookSignatures.NewSecret();
        first.Should().StartWith("whsec_").And.NotBe(second);
        Convert.FromBase64String(first["whsec_".Length..]).Should().HaveCount(32);
        var signing = () => WebhookSignatures.Sign("not-a-key", "id", 1, "{}");
        signing.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Failed_deliveries_are_tried_again_for_a_day()
    {
        var made = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);
        WebhookRetries.MaxAttempts.Should().Be(8);
        var offsets = new List<TimeSpan>();
        for (var tries = 1; WebhookRetries.NextAttemptUtc(made, tries, made + offsets.LastOrDefault()) is { } next; tries++)
        {
            offsets.Add(next - made);
        }

        offsets.Should().Equal(
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2),
            TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromHours(24));

        // After a backlog, the next try waits at least a minute instead of following at once.
        WebhookRetries.NextAttemptUtc(made, 2, made.AddMinutes(20)).Should().Be(made.AddMinutes(21));
        WebhookRetries.NextAttemptUtc(made, 0, made).Should().BeNull();
    }

    [Fact]
    public void Events_are_kept_known_once_each_and_in_order()
    {
        WebhookEvents.Normalize(["comment.added", " guide.created ", "guide.created", "user.signed_in", null]).Should().Equal("guide.created", "comment.added");
        WebhookEvents.Split("guide.deleted unknown guide.updated").Should().Equal("guide.updated", "guide.deleted");
        WebhookEvents.Join(WebhookEvents.All).Should().Be("guide.created guide.updated guide.published guide.deleted page.created page.updated page.published page.deleted comment.added");
    }

    [Fact]
    public void Domain_events_map_to_the_webhook_events_of_ext_03()
    {
        var guide = Guid.NewGuid();
        WebhookPayloads.Map(new GuideCreated(guide, "T", GuideSources.Editor)).Should().Be(new WebhookEventOf("guide.created", guide, null));
        WebhookPayloads.Map(new GuideUpdated(guide, "T", ["title", "description"]))!.Changes.Should().Equal("title", "description");
        WebhookPayloads.Map(new GuideStatusChanged(guide, "T", "Draft", "Archived"))!.Changes.Should().Equal("status");
        WebhookPayloads.Map(new GuideMoved(guide, "T", Guid.NewGuid(), Guid.NewGuid()))!.Changes.Should().Equal("folder");
        WebhookPayloads.Map(new GuideRestored(guide, "T"))!.Changes.Should().Equal("restored");
        WebhookPayloads.Map(new GuideContentChanged(guide, "T", 3))!.Should().Match<WebhookEventOf>(e => e.Event == "guide.updated" && e.Changes!.Single() == "steps");
        WebhookPayloads.Map(new GuidePublished(guide, "T"))!.Event.Should().Be("guide.published");
        WebhookPayloads.Map(new GuideDeleted(guide, "T"))!.Event.Should().Be("guide.deleted");
        WebhookPayloads.Map(new CommentAdded(Guid.NewGuid(), "Guide", guide, null, null, Guid.NewGuid(), []))!.Should().Be(new WebhookEventOf("comment.added", guide, null));

        // ADR 0074: pages have the guides' events, and comments on them are comment.added too.
        var page = Guid.NewGuid();
        WebhookPayloads.Map(new CommentAdded(Guid.NewGuid(), "Page", page, null, null, Guid.NewGuid(), [])).Should().Be(new WebhookEventOf("comment.added", page, null, ItemType.Page));
        WebhookPayloads.Map(new PageCreated(page, "T", "blank")).Should().Be(new WebhookEventOf("page.created", page, null, ItemType.Page));
        WebhookPayloads.Map(new PageUpdated(page, "T", ["title"]))!.Changes.Should().Equal("title");
        WebhookPayloads.Map(new PageUpdated(page, "T", ["blocks"]))!.Changes.Should().Equal("blocks");
        WebhookPayloads.Map(new PageStatusChanged(page, "T", "Draft", "Archived"))!.Should().Match<WebhookEventOf>(e => e.Event == "page.updated" && e.Changes!.Single() == "status");
        WebhookPayloads.Map(new PageMoved(page, "T", Guid.NewGuid(), Guid.NewGuid()))!.Changes.Should().Equal("folder");
        WebhookPayloads.Map(new PageRestored(page, "T"))!.Changes.Should().Equal("restored");
        WebhookPayloads.Map(new PagePublished(page, "T", 2))!.Event.Should().Be("page.published");
        WebhookPayloads.Map(new PageDeleted(page, "T"))!.Event.Should().Be("page.deleted");
        WebhookPayloads.Map(new PageBlocksChanged(page)).Should().BeNull("blocks are announced once editing is quiet, as page.updated");
        WebhookPayloads.Map(new PagePurged(page, "T", "trash")).Should().BeNull("the page.deleted of its move to the trash said it");
        WebhookPayloads.Map(new StepEdited(guide, Guid.NewGuid(), ["text"])).Should().BeNull("step edits are announced once editing is quiet, as guide.content_changed");
        WebhookPayloads.Map(new GuidePurged(guide, "T", "trash")).Should().BeNull("the guide.deleted of its move to the trash said it");
    }

    [Theory]
    [InlineData("http://hooks.example.com/in", false, "insecure")]
    [InlineData("ftp://hooks.example.com/in", true, "connection")]
    [InlineData("not an address", true, "connection")]
    public async Task Addresses_that_cannot_be_sent_to_fail_the_try_without_a_request(string url, bool allowHttp, string error)
    {
        // The operator's AllowHttp applies when a message is sent, not only when the webhook was saved.
        var options = Substitute.For<IOptionsMonitor<WebhookOptions>>();
        options.CurrentValue.Returns(new WebhookOptions { AllowHttp = allowHttp });
        var clients = Substitute.For<IHttpClientFactory>();
        var sender = new WebhookSender(clients, new WebhookSecrets(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()), options, TimeProvider.System);

        var attempt = await sender.SendAsync(new Webhook { Url = url, Secret = "unused" }, new WebhookDelivery { Payload = "{}" }, TestContext.Current.CancellationToken);

        attempt.Should().Be(new WebhookAttempt(false, null, error, 0));
        clients.ReceivedCalls().Should().BeEmpty();
    }

    private static WebhookAddresses Addresses(params string[] allowed)
    {
        var options = Substitute.For<IOptionsMonitor<WebhookOptions>>();
        options.CurrentValue.Returns(new WebhookOptions { AllowedPrivateHosts = [.. allowed] });
        return new WebhookAddresses(options);
    }
}
