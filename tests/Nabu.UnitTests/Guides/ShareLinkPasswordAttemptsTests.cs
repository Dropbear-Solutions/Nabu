using Microsoft.Extensions.Time.Testing;
using Nabu.Infrastructure.Guides;

namespace Nabu.UnitTests.Guides;

/// <summary>SHR-04 (ADR 0060): ten wrong passwords lock a link, for everyone, until a quarter of an hour has passed.</summary>
public sealed class ShareLinkPasswordAttemptsTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Ten_wrong_passwords_lock_the_link_and_only_that_link()
    {
        var attempts = new ShareLinkPasswordAttempts(_clock);
        var link = Guid.NewGuid();
        var other = Guid.NewGuid();
        for (var i = 0; i < ShareLinkPasswordAttempts.MaxFailures - 1; i++)
        {
            attempts.Fail(link);
        }

        attempts.IsLockedOut(link).Should().BeFalse("nine wrong passwords are not enough");
        attempts.Fail(link);
        attempts.IsLockedOut(link).Should().BeTrue();
        attempts.IsLockedOut(other).Should().BeFalse();
    }

    [Fact]
    public void The_lock_ends_when_the_window_that_began_with_the_first_wrong_password_ends()
    {
        var attempts = new ShareLinkPasswordAttempts(_clock);
        var link = Guid.NewGuid();
        attempts.Fail(link);
        _clock.Advance(TimeSpan.FromMinutes(10));
        for (var i = 1; i < ShareLinkPasswordAttempts.MaxFailures; i++)
        {
            attempts.Fail(link);
        }

        attempts.IsLockedOut(link).Should().BeTrue();
        _clock.Advance(TimeSpan.FromMinutes(5));
        attempts.IsLockedOut(link).Should().BeFalse("fifteen minutes have passed since the first wrong password");

        // A wrong password after the window starts counting again from one.
        attempts.Fail(link);
        attempts.IsLockedOut(link).Should().BeFalse();
    }
}
