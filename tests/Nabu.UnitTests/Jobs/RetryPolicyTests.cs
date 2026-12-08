using Nabu.Core.Jobs;
using Nabu.Infrastructure.Jobs;

namespace Nabu.UnitTests.Jobs;

public sealed class RetryPolicyTests
{
    [Fact]
    public void Delays_grow_exponentially_and_are_capped()
    {
        RetryPolicy.DelayAfter(1, 0).Should().Be(TimeSpan.FromSeconds(30));
        RetryPolicy.DelayAfter(2, 0).Should().Be(TimeSpan.FromSeconds(60));
        RetryPolicy.DelayAfter(3, 0).Should().Be(TimeSpan.FromSeconds(120));
        RetryPolicy.DelayAfter(30, 0).Should().Be(TimeSpan.FromHours(1));
    }

    [Fact]
    public void Jitter_adds_up_to_twenty_percent()
    {
        RetryPolicy.DelayAfter(1, 0.999).Should().BeLessThan(TimeSpan.FromSeconds(36.01)).And.BeGreaterThan(TimeSpan.FromSeconds(35.9));
    }

    [Fact]
    public void Error_descriptions_are_type_and_message_only_and_bounded()
    {
        JobProcessor.Describe(new InvalidOperationException("boom")).Should().Be("InvalidOperationException: boom");
        JobProcessor.Describe(new InvalidOperationException(new string('x', 5000))).Length.Should().Be(2000);
    }
}
