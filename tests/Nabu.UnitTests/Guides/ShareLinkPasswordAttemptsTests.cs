using Microsoft.Extensions.Time.Testing;
using Nabu.Infrastructure.Guides;

namespace Nabu.UnitTests.Guides;

/// <summary>
/// SHR-04 (ADR 0060): wrong passwords are counted per link and address. Ten from one address shut that address out of
/// the link for a quarter of an hour; a hundred from all addresses together shut the link for everyone.
/// </summary>
public sealed class ShareLinkPasswordAttemptsTests
{
    private const string Guesser = "203.0.113.7";
    private const string Reader = "198.51.100.20";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Ten_wrong_passwords_shut_out_that_address_from_that_link_only()
    {
        var attempts = new ShareLinkPasswordAttempts(_clock);
        var link = Guid.NewGuid();
        var other = Guid.NewGuid();
        for (var i = 0; i < ShareLinkPasswordAttempts.PerAddress - 1; i++)
        {
            attempts.Fail(link, Guesser);
        }

        attempts.IsLockedOut(link, Guesser).Should().BeFalse("nine wrong passwords are not enough");
        attempts.Fail(link, Guesser);
        attempts.IsLockedOut(link, Guesser).Should().BeTrue();
        attempts.IsLockedOut(link, Reader).Should().BeFalse("someone else can still give the password");
        attempts.IsLockedOut(other, Guesser).Should().BeFalse("other links are not affected");
    }

    [Fact]
    public void Wrong_passwords_from_many_addresses_together_shut_the_link_for_everyone()
    {
        var attempts = new ShareLinkPasswordAttempts(_clock);
        var link = Guid.NewGuid();
        for (var i = 0; i < ShareLinkPasswordAttempts.PerLink - 1; i++)
        {
            attempts.Fail(link, $"203.0.113.{i % 250}");
        }

        attempts.IsLockedOut(link, Reader).Should().BeFalse();
        attempts.Fail(link, "192.0.2.1");
        attempts.IsLockedOut(link, Reader).Should().BeTrue("a guess spread over many addresses gets nowhere either");
        _clock.Advance(ShareLinkPasswordAttempts.Window);
        attempts.IsLockedOut(link, Reader).Should().BeFalse();
    }

    [Fact]
    public void The_lock_ends_when_the_window_that_began_with_the_first_wrong_password_ends()
    {
        var attempts = new ShareLinkPasswordAttempts(_clock);
        var link = Guid.NewGuid();
        attempts.Fail(link, Guesser);
        _clock.Advance(TimeSpan.FromMinutes(10));
        for (var i = 1; i < ShareLinkPasswordAttempts.PerAddress; i++)
        {
            attempts.Fail(link, Guesser);
        }

        attempts.IsLockedOut(link, Guesser).Should().BeTrue();
        _clock.Advance(TimeSpan.FromMinutes(5));
        attempts.IsLockedOut(link, Guesser).Should().BeFalse("fifteen minutes have passed since the first wrong password");

        // A wrong password after the window starts counting again from one.
        attempts.Fail(link, Guesser);
        attempts.IsLockedOut(link, Guesser).Should().BeFalse();
    }
}
