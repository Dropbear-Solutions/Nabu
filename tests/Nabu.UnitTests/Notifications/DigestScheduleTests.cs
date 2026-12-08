using Nabu.Core.Notifications;

namespace Nabu.UnitTests.Notifications;

/// <summary>
/// COL-06 and NFR-08 (ADR 0041): the daily digest goes out at the digest hour where each person is, clock changes and
/// unknown time zones included.
/// </summary>
public sealed class DigestScheduleTests
{
    private static readonly DateOnly Winter = new(2027, 1, 15);

    [Theory]
    [InlineData("Europe/London", "2027-01-15", 8, "2027-01-15T08:00:00")]
    [InlineData("Europe/London", "2027-07-15", 8, "2027-07-15T07:00:00")]
    [InlineData("America/New_York", "2027-01-15", 8, "2027-01-15T13:00:00")]
    [InlineData("Asia/Tokyo", "2027-01-15", 8, "2027-01-14T23:00:00")]
    [InlineData("Pacific/Auckland", "2027-01-15", 8, "2027-01-14T19:00:00")]
    [InlineData("UTC", "2027-01-15", 0, "2027-01-15T00:00:00")]
    [InlineData("Not/A_Zone", "2027-01-15", 8, "2027-01-15T08:00:00")]
    [InlineData(null, "2027-01-15", 23, "2027-01-15T23:00:00")]
    public void The_digest_moment_is_the_digest_hour_where_the_person_is(string? timeZone, string day, int hour, string expectedUtc)
    {
        DigestSchedule.MomentUtc(DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture), timeZone, hour)
            .Should().Be(DateTime.SpecifyKind(DateTime.Parse(expectedUtc, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc));
    }

    [Fact]
    public void An_hour_skipped_by_the_clock_change_moves_to_the_first_time_that_exists()
    {
        // London goes from 01:00 GMT to 02:00 BST on 28 March 2027: 01:00 does not exist, 02:00 BST is 01:00 UTC.
        DigestSchedule.MomentUtc(new DateOnly(2027, 3, 28), "Europe/London", 1).Should().Be(new DateTime(2027, 3, 28, 1, 0, 0, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData("Europe/London", "2027-01-15T07:59:00", null)]
    [InlineData("Europe/London", "2027-01-15T08:00:00", "2027-01-15")]
    [InlineData("Europe/London", "2027-01-15T23:59:00", "2027-01-15")]
    [InlineData("Asia/Tokyo", "2027-01-14T22:59:00", null)]
    [InlineData("Asia/Tokyo", "2027-01-14T23:00:00", "2027-01-15")]
    [InlineData("America/New_York", "2027-01-15T12:30:00", null)]
    [InlineData("America/New_York", "2027-01-15T13:30:00", "2027-01-15")]
    [InlineData("America/New_York", "2027-01-16T03:00:00", "2027-01-15")]
    public void A_day_is_due_once_its_digest_moment_has_passed_where_the_person_is(string timeZone, string utcNow, string? dueDay)
    {
        var now = DateTime.SpecifyKind(DateTime.Parse(utcNow, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
        var expected = dueDay is null ? (DateOnly?)null : DateOnly.Parse(dueDay, System.Globalization.CultureInfo.InvariantCulture);

        DigestSchedule.DueDay(now, timeZone, 8).Should().Be(expected);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(24)]
    public void The_digest_hour_is_an_hour_of_the_day(int hour)
    {
        var moment = () => DigestSchedule.MomentUtc(Winter, "UTC", hour);
        moment.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void A_digest_holds_at_most_a_week()
    {
        DigestSchedule.MaxAge.Should().Be(TimeSpan.FromDays(7));
    }
}
