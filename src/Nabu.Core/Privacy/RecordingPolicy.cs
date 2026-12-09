namespace Nabu.Core.Privacy;

/// <summary>
/// PRV-04, PRV-05 and CAP-16 (ADR 0047): what a workspace asks of the recorders that record into it, which the browser
/// extension reads before it records (and the desktop recorder will). Only enabled rules are in it.
/// </summary>
/// <param name="StrictMode">Everyone who records into the workspace does so in strict mode (PRV-04).</param>
/// <param name="Detectors">
/// The workspace's detector choices, which strict mode uses on the person's computer. <see cref="RedactionSettings.Enabled"/>
/// says whether the server finds and blurs sensitive data in new guides; strict mode uses the detectors chosen here either way.
/// </param>
/// <param name="Patterns">The workspace's own patterns (.NET regular expressions, matched without regard to case).</param>
/// <param name="Selectors">CSS selectors whose elements are blurred in every screenshot, and whose text stays out of steps (PRV-05).</param>
/// <param name="WindowNames">Windows the desktop recorder blurs, by a part of their title (ADR 0068).</param>
/// <param name="BlockedSites">Sites never recorded (CAP-16), as <see cref="SitePatterns"/> patterns.</param>
/// <param name="AllowedSites">Sites recorded; when there are any, only these are (CAP-16).</param>
public sealed record RecordingPolicy(
    bool StrictMode,
    RedactionSettings Detectors,
    IReadOnlyList<CustomPattern> Patterns,
    IReadOnlyList<string> Selectors,
    IReadOnlyList<string> WindowNames,
    IReadOnlyList<string> BlockedSites,
    IReadOnlyList<string> AllowedSites)
{
    /// <summary>Controls the desktop recorder blurs, by their UI Automation name or automation id (ADR 0068).</summary>
    public IReadOnlyList<string> ControlNames { get; init; } = [];
}
