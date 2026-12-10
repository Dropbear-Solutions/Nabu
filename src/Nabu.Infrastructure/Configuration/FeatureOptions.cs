using Microsoft.Extensions.Options;
using Nabu.Core.Features;

namespace Nabu.Infrastructure.Configuration;

/// <summary>
/// ADR 0020: the <c>Features</c> section. Every flag is off by default. v1.0 has none: <c>DesktopUpload</c> was removed
/// when the desktop recorder was finished, and a setting left for it is ignored.
/// </summary>
public sealed class FeatureOptions
{
    public const string SectionName = "Features";
}

/// <summary>Reads <see cref="FeatureOptions"/> on every call, so a test can switch a feature on for one instance.</summary>
internal sealed class FeatureFlags(IOptionsMonitor<FeatureOptions> options) : IFeatureFlags
{
    public bool IsEnabled(Feature feature)
    {
        _ = options.CurrentValue;
        return feature switch
        {
            _ => false,
        };
    }
}
