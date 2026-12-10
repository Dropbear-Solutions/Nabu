namespace Nabu.Core.Features;

/// <summary>
/// Features that are still being built (ADR 0020). Each is off unless its <c>Features:{Name}</c> setting is true; a
/// switched-off feature answers 404 and shows nothing. A flag is removed in the release that finishes its feature.
/// None is left in v1.0: the last, <c>DesktopUpload</c> (DSK-06), went when the desktop recorder was finished. The
/// mechanism stays for features built after v1.0.
/// </summary>
#pragma warning disable CA1008 // No member is needed while no feature is behind a flag.
public enum Feature
{
}
#pragma warning restore CA1008

/// <summary>Whether an unfinished feature is switched on for this server (ADR 0020).</summary>
public interface IFeatureFlags
{
    bool IsEnabled(Feature feature);
}
