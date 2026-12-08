using System.Text.Json;
using Microsoft.Extensions.Options;
using Nabu.Core.Features;
using Nabu.Infrastructure.Configuration;
using NSubstitute;

namespace Nabu.UnitTests.Configuration;

/// <summary>ADR 0020: unfinished features are off unless switched on, and each flag switches only its own feature.</summary>
public sealed class FeatureFlagsTests
{
    [Fact]
    public void Every_feature_is_off_by_default()
    {
        var flags = Flags(new FeatureOptions());
        Enum.GetValues<Feature>().Should().AllSatisfy(f => flags.IsEnabled(f).Should().BeFalse());
    }

    [Theory]
    [InlineData(Feature.Ai)]
    [InlineData(Feature.DesktopUpload)]
    public void A_flag_switches_on_its_own_feature_only(Feature feature)
    {
        var options = new FeatureOptions();
        typeof(FeatureOptions).GetProperty(feature.ToString())!.SetValue(options, true);
        var flags = Flags(options);

        Enum.GetValues<Feature>().Should().AllSatisfy(f => flags.IsEnabled(f).Should().Be(f == feature));
    }

    [Fact]
    public void Every_feature_has_a_setting_and_the_shipped_settings_leave_them_off()
    {
        Enum.GetValues<Feature>().Select(f => f.ToString())
            .Should().BeEquivalentTo(typeof(FeatureOptions).GetProperties().Select(p => p.Name));

        var settings = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var shipped = settings.RootElement.GetProperty(FeatureOptions.SectionName);
        Enum.GetValues<Feature>().Should().AllSatisfy(f => shipped.GetProperty(f.ToString()).GetBoolean().Should().BeFalse());
    }

    private static FeatureFlags Flags(FeatureOptions options)
    {
        var monitor = Substitute.For<IOptionsMonitor<FeatureOptions>>();
        monitor.CurrentValue.Returns(options);
        return new FeatureFlags(monitor);
    }
}
