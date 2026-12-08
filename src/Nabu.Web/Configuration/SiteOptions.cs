namespace Nabu.Web.Configuration;

/// <summary>Presentation settings shown in the page chrome.</summary>
public sealed class SiteOptions
{
    public const string SectionName = "Site";

    /// <summary>
    /// AGPL-3.0 section 13: users interacting with the server over a network must be offered the source code.
    /// Forks that change the code must point this at their own source.
    /// </summary>
    public string SourceCodeUrl { get; set; } = "https://github.com/benringrose/Nabu";
}
