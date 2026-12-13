using System.ComponentModel.DataAnnotations;
using Nabu.Core.Analytics;
using Nabu.Infrastructure.Analytics;

namespace Nabu.UnitTests.Analytics;

/// <summary>ANL-06: the server's limit on what workspaces record (<c>Analytics:MaxMode</c>).</summary>
public sealed class AnalyticsLimitTests
{
    [Theory]
    [InlineData(AnalyticsMode.Named, AnalyticsMode.Named, AnalyticsMode.Named)]
    [InlineData(AnalyticsMode.Named, AnalyticsMode.Anonymous, AnalyticsMode.Anonymous)]
    [InlineData(AnalyticsMode.Named, AnalyticsMode.Off, AnalyticsMode.Off)]
    [InlineData(AnalyticsMode.Anonymous, AnalyticsMode.Named, AnalyticsMode.Anonymous)]
    [InlineData(AnalyticsMode.Anonymous, AnalyticsMode.Off, AnalyticsMode.Off)]
    [InlineData(AnalyticsMode.Off, AnalyticsMode.Named, AnalyticsMode.Off)]
    public void A_workspace_runs_under_the_less_detailed_of_its_choice_and_the_limit(AnalyticsMode chosen, AnalyticsMode limit, AnalyticsMode expected)
    {
        AnalyticsModes.Cap(chosen, limit).Should().Be(expected);
        AnalyticsModes.IsAllowed(chosen, limit).Should().Be(chosen == expected);
    }

    [Theory]
    [InlineData("Identified", AnalyticsMode.Named)]
    [InlineData("identified", AnalyticsMode.Named)]
    [InlineData("Named", AnalyticsMode.Named)]
    [InlineData(" Anonymous ", AnalyticsMode.Anonymous)]
    [InlineData("OFF", AnalyticsMode.Off)]
    public void The_limit_is_read_as_the_brief_and_the_enum_name_it(string value, AnalyticsMode expected) =>
        AnalyticsModes.ParseLimit(value).Should().Be(expected);

    [Fact]
    public void An_unknown_limit_stops_the_server_from_starting()
    {
        var options = new AnalyticsOptions { MaxMode = "Everything" };
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true).Should().BeFalse();
        results.Should().ContainSingle(r => r.ErrorMessage!.Contains("Analytics:MaxMode", StringComparison.Ordinal));
        new AnalyticsOptions().Limit.Should().Be(AnalyticsMode.Named, "the default allows every mode, as before");
    }
}
