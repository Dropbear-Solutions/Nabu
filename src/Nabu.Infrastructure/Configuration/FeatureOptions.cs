using Microsoft.Extensions.Options;
using Nabu.Core.Features;

namespace Nabu.Infrastructure.Configuration;

/// <summary>ADR 0020: the <c>Features</c> section. Every flag is off by default.</summary>
public sealed class FeatureOptions
{
    public const string SectionName = "Features";

    public bool Ai { get; set; }

    public bool DesktopUpload { get; set; }
}

/// <summary>Reads <see cref="FeatureOptions"/> on every call, so a test can switch a feature on for one instance.</summary>
internal sealed class FeatureFlags(IOptionsMonitor<FeatureOptions> options) : IFeatureFlags
{
    public bool IsEnabled(Feature feature)
    {
        var current = options.CurrentValue;
        return feature switch
        {
            Feature.Ai => current.Ai,
            Feature.DesktopUpload => current.DesktopUpload,
            _ => false,
        };
    }
}
