using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Media;

namespace Nabu.Web.Workspaces;

/// <summary>
/// BRD-01 and BRD-04 (ADR 0066): the workspace a page wears the colours of: its name, logo (a signed address), colour
/// and whether a shared guide says "Made with Nabu". <see cref="IsShared"/> pages show a workspace's guide to people
/// outside it (share links, embeds).
/// </summary>
public sealed record WorkspaceBrand(Guid WorkspaceId, string Name, string? Colour, string? LogoUrl, bool ShowNabuCredit, bool IsShared)
{
    /// <summary>The address of the colour's style sheet (<see cref="BrandStyles"/>), when the workspace has a colour.</summary>
    public string? StyleSheet => Colour is { } colour ? BrandStyles.PathFor(colour) : null;
}

/// <summary>
/// BRD-01 (ADR 0066): which workspace the page belongs to, for its layout. The request's workspace by default; pages
/// that show a guide to people outside its workspace (share links, embeds) name the guide's with <see cref="UseShared"/>.
/// Loaded once per request.
/// </summary>
public sealed class PageBrand(NabuDbContext db, CurrentWorkspace current, MediaUrlSigner media)
{
    private Guid? _shared;
    private WorkspaceBrand? _brand;
    private bool _loaded;

    /// <summary>The page shows a guide of <paramref name="workspaceId"/> to people outside it.</summary>
    public void UseShared(Guid workspaceId)
    {
        _shared = workspaceId;
        _loaded = false;
    }

    public async Task<WorkspaceBrand?> GetAsync(CancellationToken cancellationToken)
    {
        if (_loaded)
        {
            return _brand;
        }

        var workspaceId = _shared ?? (await current.GetAsync(cancellationToken))?.WorkspaceId;
        _brand = workspaceId is not { } id
            ? null
            : await db.Workspaces.AsNoTracking()
                .Where(w => w.Id == id)
                .Select(w => new { w.Id, w.Name, w.BrandColour, w.LogoBlobKey, w.ShowNabuCredit })
                .SingleOrDefaultAsync(cancellationToken) is { } w
                ? new WorkspaceBrand(w.Id, w.Name, w.BrandColour, w.LogoBlobKey is { } key ? media.CreateUrl(key) : null, w.ShowNabuCredit, _shared is not null)
                : null;
        _loaded = true;
        return _brand;
    }
}

/// <summary>
/// BRD-01 (ADR 0066): a workspace colour as CSS custom properties, made readable (WCAG 2.2 AA, 4.5:1): the colour
/// darkened until white text reads on it and it reads on white, for buttons, links and controls; and lightened until
/// it reads on the dark page, for links in dark mode. <c>site.css</c> puts them in place of Bootstrap's blue on pages
/// whose <c>html</c> has the class <c>branded</c>. The sheet depends on the colour alone, so it is cached for good.
/// </summary>
public static class BrandStyles
{
    public const string Prefix = "/brand/";

    public static string PathFor(string colour) => Prefix + colour.TrimStart('#').ToLowerInvariant() + ".css";

    public static string Css(string colour)
    {
        ArgumentNullException.ThrowIfNull(colour);
        var accent = Branding.ReadableOnWhite(colour);
        var hover = Branding.Darker(accent, 0.85);
        var text = Branding.TextOn(accent);
        var darkLink = Branding.ReadableOnDark(colour);
        var darkHover = Branding.Lighter(darkLink, 0.2);
        var css = new StringBuilder();
        css.Append(CultureInfo.InvariantCulture, $"/* BRD-01 (ADR 0066): the workspace colour {colour}, made readable. */\n");
        css.Append(CultureInfo.InvariantCulture, $"html.branded {{\n  --nabu-brand: {accent};\n  --nabu-brand-rgb: {Branding.Rgb(accent)};\n  --nabu-brand-hover: {hover};\n  --nabu-brand-text: {text};\n");
        css.Append(CultureInfo.InvariantCulture, $"  --nabu-brand-link: {accent};\n  --nabu-brand-link-rgb: {Branding.Rgb(accent)};\n  --nabu-brand-link-hover: {hover};\n  --nabu-brand-link-hover-rgb: {Branding.Rgb(hover)};\n}}\n");
        css.Append(CultureInfo.InvariantCulture, $"html.branded[data-bs-theme=dark] {{\n  --nabu-brand-link: {darkLink};\n  --nabu-brand-link-rgb: {Branding.Rgb(darkLink)};\n  --nabu-brand-link-hover: {darkHover};\n  --nabu-brand-link-hover-rgb: {Branding.Rgb(darkHover)};\n}}\n");
        return css.ToString();
    }
}
