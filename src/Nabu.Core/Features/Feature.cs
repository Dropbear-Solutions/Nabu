namespace Nabu.Core.Features;

/// <summary>
/// Features that are still being built (ADR 0020). Each is off unless its <c>Features:{Name}</c> setting is true; a
/// switched-off feature answers 404 and shows nothing. A flag is removed in the release that finishes its feature.
/// </summary>
public enum Feature
{
    /// <summary>AI-01 to AI-08.</summary>
    Ai,

    /// <summary>DSK-06: uploads from the Windows desktop recorder.</summary>
    DesktopUpload,
}

/// <summary>Whether an unfinished feature is switched on for this server (ADR 0020).</summary>
public interface IFeatureFlags
{
    bool IsEnabled(Feature feature);
}
