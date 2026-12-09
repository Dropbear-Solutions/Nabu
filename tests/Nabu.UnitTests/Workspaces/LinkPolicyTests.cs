using Nabu.Core.Workspaces;

namespace Nabu.UnitTests.Workspaces;

/// <summary>ADM-03 and SHR-05 (ADR 0075): a workspace's rules for share links.</summary>
public sealed class LinkPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 15, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(null, true)]
    [InlineData(1, true)]
    [InlineData(3650, true)]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    [InlineData(3651, false)]
    public void A_limit_is_none_or_1_to_3650_days(int? days, bool valid) =>
        LinkPolicy.IsValidMaxExpiryDays(days).Should().Be(valid);

    [Fact]
    public void Only_links_anyone_can_open_need_a_password()
    {
        var policy = new LinkPolicy(RequirePublicLinkPassword: true, MaxExpiryDays: null);
        policy.NeedsPassword(LinkAccess.Anyone).Should().BeTrue();
        policy.NeedsPassword(LinkAccess.Workspace).Should().BeFalse();
        LinkPolicy.None.NeedsPassword(LinkAccess.Anyone).Should().BeFalse();
    }

    [Fact]
    public void The_latest_expiry_allows_the_whole_last_day_in_any_time_zone()
    {
        new LinkPolicy(false, 30).LatestExpiryUtc(Now).Should().Be(Now.AddDays(31));
        LinkPolicy.None.LatestExpiryUtc(Now).Should().BeNull();
    }

    [Fact]
    public void A_link_meets_the_rules_with_a_password_when_anyone_can_open_it_and_an_early_enough_expiry()
    {
        var policy = new LinkPolicy(RequirePublicLinkPassword: true, MaxExpiryDays: 30);

        policy.IsMetBy(LinkAccess.Anyone, hasPassword: true, Now.AddDays(10), Now).Should().BeTrue();
        policy.IsMetBy(LinkAccess.Workspace, hasPassword: false, Now.AddDays(31), Now).Should().BeTrue();
        policy.IsMetBy(LinkAccess.Anyone, hasPassword: false, Now.AddDays(10), Now).Should().BeFalse("anyone can open it without a password");
        policy.IsMetBy(LinkAccess.Workspace, hasPassword: false, expiresUtc: null, Now).Should().BeFalse("it never ends");
        policy.IsMetBy(LinkAccess.Workspace, hasPassword: false, Now.AddDays(32), Now).Should().BeFalse("it works too long");
        LinkPolicy.None.IsMetBy(LinkAccess.Anyone, hasPassword: false, expiresUtc: null, Now).Should().BeTrue();
    }

    [Fact]
    public void A_workspace_gives_its_rules()
    {
        var policy = LinkPolicy.For(new Workspace { RequirePublicLinkPassword = true, MaxLinkExpiryDays = 7 });
        policy.Should().Be(new LinkPolicy(true, 7));
        policy.IsNone.Should().BeFalse();
        LinkPolicy.For(new Workspace()).IsNone.Should().BeTrue();
    }
}
