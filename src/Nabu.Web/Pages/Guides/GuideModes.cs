namespace Nabu.Web.Pages.Guides;

/// <summary>SHR-07 (ADR 0060): how a guide is shown: every step in one list, one step at a time, or its text only.</summary>
public enum GuideMode
{
    Scroll,
    Steps,
    Text,
}

/// <summary>SHR-07: the <c>mode</c> of a viewer's address.</summary>
public static class GuideModes
{
    public const string QueryName = "mode";

    public static GuideMode Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "steps" => GuideMode.Steps,
        "text" => GuideMode.Text,
        _ => GuideMode.Scroll,
    };

    public static string Value(GuideMode mode) => mode.ToString().ToLowerInvariant();
}
