using Nabu.Core.Library;
using Nabu.Infrastructure.Library;

namespace Nabu.UnitTests.Library;

/// <summary>LIB-09 (ADR 0032): a bulk action pushes progress in steps of about 1%, so a page gets about 100 messages at most.</summary>
public sealed class BulkActionProgressTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(100, 100)]
    [InlineData(101, 51)]
    [InlineData(199, 100)]
    [InlineData(250, 84)]
    [InlineData(BulkAction.MaxGuides, 100)]
    public void Progress_is_pushed_about_every_percent_and_after_the_last_guide(int total, int messages)
    {
        var steps = Enumerable.Range(1, total).Where(position => BulkActionJobHandler.IsProgressStep(position, total)).ToList();

        steps.Should().HaveCount(messages);
        steps.Should().EndWith(total, "the last guide always reports");
    }
}
