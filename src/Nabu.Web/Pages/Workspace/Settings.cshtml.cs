using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Email;
using Nabu.Core.Imaging;
using Nabu.Core.Jobs;
using Nabu.Core.Storage;
using Nabu.Core.Workspaces;
using Nabu.Infrastructure.Configuration;
using Nabu.Infrastructure.Data;
using Nabu.Infrastructure.Library;
using Nabu.Infrastructure.Email;
using Nabu.Infrastructure.Guides;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Localization;
using Nabu.Infrastructure.Media;
using Nabu.Infrastructure.Workspaces;
using Nabu.Web.Accounts;
using Nabu.Web.Localization;
using Nabu.Web.Security;
using Nabu.Web.Workspaces;

namespace Nabu.Web.Pages.Workspace;

/// <summary>
/// ADM-02: workspace name, logo and default link access. BRD-02 (ADR 0061): the colour and footer text of exports.
/// GEN-05: whether new guides zoom to what was clicked.
/// ADM-10: read-only email panel with a test email. SEC-16: an owner can let people from their own Microsoft
/// organisation join automatically. SEC-03 (ADR 0036): whether members who sign in with a password must set up
/// two-factor sign-in.
/// </summary>
[EnableRateLimiting(RateLimits.Email)]
[RequestSizeLimit(MaxLogoBytes + 64 * 1024)]
[RequestFormLimits(MultipartBodyLengthLimit = MaxLogoBytes + 64 * 1024)]
public sealed class SettingsModel(
    WorkspaceService workspaces,
    CurrentWorkspace current,
    IImageProcessor images,
    IBlobStore blobs,
    MediaUrlSigner media,
    EmailSettingsSummary emailSettings,
    IEmailQueue emailQueue,
    NabuDbContext db,
    UserManager<NabuUser> users,
    IDataProtectionProvider dataProtection,
    MicrosoftAccountService microsoft,
    IOptions<MicrosoftAuthenticationOptions> microsoftOptions,
    TrashService trash,
    SharingService sharing,
    IOptions<LocalAccountOptions> localAccounts,
    IOptions<Nabu.Infrastructure.Analytics.AnalyticsOptions> analyticsOptions,
    IStringLocalizer<SharedResource> l) : PageModel
{
    private const int MaxLogoBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan TestTokenLifetime = TimeSpan.FromMinutes(15);

    [BindProperty]
    public SettingsInput Input { get; set; } = new();

    public string? LogoUrl { get; private set; }

    public EmailSettingsSummary Email => emailSettings;

    /// <summary>The role people joining through Microsoft get, as configured (Authentication:Microsoft:DefaultRole).</summary>
    public string DefaultRoleName => Enum.TryParse<WorkspaceRole>(microsoftOptions.Value.DefaultRole, ignoreCase: true, out var role)
        ? l.Role(role)
        : microsoftOptions.Value.DefaultRole;

    /// <summary>SEC-16: Microsoft sign-in is set up on this server.</summary>
    public bool MicrosoftConfigured => microsoft.IsConfigured;

    public MicrosoftAuthenticationOptions MicrosoftOptions => microsoftOptions.Value;

    public bool IsOwner { get; private set; }

    /// <summary>LIB-08: the workspace's own trash retention in days; empty means the server's default.</summary>
    [BindProperty]
    public int? TrashRetentionDays { get; set; }

    /// <summary>LIB-08: the server's default number of days (Storage:DeletedGuideRetentionDays).</summary>
    public int DefaultTrashRetentionDays => trash.RetentionDays(null);

    /// <summary>SEC-03: people can sign in with a password on this server (otherwise their provider decides on a second factor).</summary>
    public bool PasswordSignIn => localAccounts.Value.Enabled;

    /// <summary>SEC-03: the server requires two-factor sign-in everywhere (Authentication:LocalAccounts:Require2fa).</summary>
    public bool RequiredByServer => localAccounts.Value.Require2fa;

    /// <summary>SEC-03: this workspace requires two-factor sign-in of members who sign in with a password.</summary>
    public bool RequireTwoFactor { get; private set; }

    /// <summary>ADM-03 (ADR 0044): share links can be open to anyone.</summary>
    public bool AllowPublicLinks { get; private set; } = true;

    /// <summary>ADM-03 (ADR 0044): people from outside can be invited as Guests.</summary>
    public bool AllowGuests { get; private set; } = true;

    /// <summary>ADM-03 (ADR 0075): links anyone can open must have a password.</summary>
    public bool RequirePublicLinkPassword { get; private set; }

    /// <summary>ADM-03 and SHR-05 (ADR 0075): the most days a link works; null for no limit.</summary>
    public int? MaxLinkExpiryDays { get; private set; }

    /// <summary>ADM-03 and SHR-05 (ADR 0075): links that work now but were made before the rules and do not meet them.</summary>
    public (int WithoutPassword, int TooLong) LinksOutsidePolicy { get; private set; }

    /// <summary>ADM-03: the workspace's Guests, whether they have access now or not.</summary>
    public int Guests { get; private set; }

    /// <summary>SHR-11: the workspace's share links that work now, and how many of them anyone can open.</summary>
    public (int All, int Anyone) ActiveLinks { get; private set; }

    /// <summary>SHR-06 (ADR 0060): the sites that may show the workspace's guides, one per line.</summary>
    [BindProperty]
    public string? EmbedSitesText { get; set; }

    /// <summary>ANL-06 (ADR 0063): what is recorded about who reads the workspace's guides.</summary>
    public Nabu.Core.Analytics.AnalyticsMode AnalyticsMode { get; private set; }

    /// <summary>ANL-02: how many days single readings, and so the names of readers, are kept.</summary>
    public int ViewRetentionDays => analyticsOptions.Value.ViewRetentionDays;

    /// <summary>ANL-06: the most detailed mode this server allows (<c>Analytics:MaxMode</c>).</summary>
    public Nabu.Core.Analytics.AnalyticsMode AnalyticsLimit => analyticsOptions.Value.Limit;

    /// <summary>ANL-06: the mode the workspace's analytics actually run under: its choice, within the server's limit.</summary>
    public Nabu.Core.Analytics.AnalyticsMode EffectiveAnalyticsMode => Nabu.Core.Analytics.AnalyticsModes.Cap(AnalyticsMode, AnalyticsLimit);

    /// <summary>BRD-02 (ADR 0061): the colour of exports, <c>#rrggbb</c>; empty for Nabu's blue.</summary>
    [BindProperty]
    public string? BrandColour { get; set; }

    /// <summary>BRD-02 (ADR 0061): the line of text at the foot of every page of an export.</summary>
    [BindProperty]
    public string? ExportFooter { get; set; }

    /// <summary>BRD-01 (ADR 0075): what the page says when text in the colour is hard to read on white; null when it reads.</summary>
    public string? BrandContrastWarning { get; private set; }

    /// <summary>BRD-04 (ADR 0066, 0080): whether shared guides and exports say "Made with Nabu".</summary>
    [BindProperty]
    public bool ShowNabuCredit { get; set; } = true;

    /// <summary>SEC-03: active members who sign in with a password and have not set up two-factor sign-in.</summary>
    public int MembersWithoutTwoFactor { get; private set; }

    /// <summary>The Microsoft organisation whose people join this workspace automatically, if any.</summary>
    public string? BoundTenantId { get; private set; }

    /// <summary>The work or school tenant of the signed-in user's linked Microsoft account, if any.</summary>
    public string? OwnTenantId { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        var workspace = await LoadAsync(cancellationToken);
        if (workspace is null)
        {
            return Forbid();
        }

        Input = new SettingsInput { Name = workspace.Name, DefaultLinkAccess = workspace.DefaultLinkAccess, AutoZoom = workspace.AutoZoom };
        TrashRetentionDays = workspace.TrashRetentionDays;
        return Page();
    }

    /// <summary>LIB-08: how long deleted guides and folders stay in the trash.</summary>
    public async Task<IActionResult> OnPostTrashAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        // Only this form's field counts: the other forms' fields are not sent with it.
        if (ModelState.GetFieldValidationState(nameof(TrashRetentionDays)) == Microsoft.AspNetCore.Mvc.ModelBinding.ModelValidationState.Invalid)
        {
            TempData["ErrorMessage"] = l["Enter a number of days from {0} to {1}, or leave it empty for the server's default.", Core.Workspaces.Workspace.MinTrashRetentionDays, Core.Workspaces.Workspace.MaxTrashRetentionDays].Value;
            return RedirectToPage(null, null, "trash");
        }

        var result = await workspaces.SetTrashRetentionAsync(session.WorkspaceId, session.UserId, TrashRetentionDays, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Settings saved."].Value : result.Error;
        return RedirectToPage(null, null, "trash");
    }

    /// <summary>
    /// ADM-03 (ADR 0044): whether links for anyone and guests are allowed. ADM-03 and SHR-05 (ADR 0075): a password on
    /// links anyone can open, and the most days a link works (empty for no limit).
    /// </summary>
    public async Task<IActionResult> OnPostSharingAsync(bool allowPublicLinks, bool allowGuests, bool requirePublicLinkPassword, int? maxLinkExpiryDays, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        if (ModelState.TryGetValue(nameof(maxLinkExpiryDays), out var days) && days.Errors.Count > 0)
        {
            TempData["ErrorMessage"] = l["Choose how many days links can work: 1 to {0}, or leave it empty for no limit.", LinkPolicy.MaxDays].Value;
            return RedirectToPage(null, null, "sharing-policy");
        }

        var policy = new SharingPolicy(allowPublicLinks, allowGuests, requirePublicLinkPassword, maxLinkExpiryDays);
        var result = await workspaces.SetSharingPolicyAsync(session.WorkspaceId, session.UserId, policy, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Settings saved."].Value : result.Error;
        return RedirectToPage(null, null, "sharing-policy");
    }

    /// <summary>SHR-06 (ADR 0060): the sites that may show the workspace's guides in a frame.</summary>
    public async Task<IActionResult> OnPostEmbedAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await workspaces.SetEmbedSitesAsync(session.WorkspaceId, session.UserId, EmbedSitesText, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Settings saved."].Value : result.Error;
        return RedirectToPage(null, null, "embedding");
    }

    /// <summary>ANL-06 (ADR 0063): anonymous counts, named readers, or nothing recorded.</summary>
    public async Task<IActionResult> OnPostAnalyticsAsync(Nabu.Core.Analytics.AnalyticsMode? analyticsMode, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = analyticsMode is { } mode
            ? await workspaces.SetAnalyticsModeAsync(session.WorkspaceId, session.UserId, mode, cancellationToken)
            : Nabu.Core.Common.OperationResult.Fail(l["Choose what analytics record."]);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Settings saved."].Value : result.Error;
        return RedirectToPage(null, null, "analytics");
    }

    /// <summary>
    /// BRD-01, BRD-02 and BRD-04 (ADR 0061, ADR 0066): the workspace's colour (in the app, its viewer and its exports),
    /// the footer text of its exports, and whether shared guides say "Made with Nabu".
    /// </summary>
    public async Task<IActionResult> OnPostBrandingAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await workspaces.SetBrandingAsync(session.WorkspaceId, session.UserId, BrandColour, ExportFooter, ShowNabuCredit, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Settings saved."].Value : result.Error;
        return RedirectToPage(null, null, "branding");
    }

    /// <summary>
    /// SHR-11 (ADR 0060), for incident response: turns off every share link of the workspace, or only those anyone can
    /// open, in one go.
    /// </summary>
    public async Task<IActionResult> OnPostRevokeLinksAsync(bool anyoneOnly, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await sharing.RevokeAllLinksAsync(session.WorkspaceId, session.UserId, session.Role, anyoneOnly, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = !result.Succeeded ? result.Error
            : result.Value == 1 ? l["1 share link was turned off."].Value
            : l["{0} share links were turned off.", result.Value].Value;
        return RedirectToPage(null, null, "share-links");
    }

    /// <summary>SEC-03 (ADR 0036): whether members who sign in with a password must set up two-factor sign-in.</summary>
    public async Task<IActionResult> OnPostTwoFactorAsync(bool requireTwoFactor, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await workspaces.SetRequireTwoFactorAsync(session.WorkspaceId, session.UserId, requireTwoFactor, localAccounts.Value.Enabled, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Settings saved."].Value : result.Error;
        return RedirectToPage(null, null, "two-factor");
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        if (!ModelState.IsValid)
        {
            await LoadAsync(cancellationToken);
            return Page();
        }

        var result = await workspaces.UpdateSettingsAsync(session.WorkspaceId, session.UserId, Input.Name, Input.DefaultLinkAccess, Input.AutoZoom, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Settings saved."].Value : result.Error;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostLogoAsync(IFormFile? logo, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        if (logo is null || logo.Length == 0)
        {
            TempData["ErrorMessage"] = l["Choose an image to upload."].Value;
            return RedirectToPage(null, null, "branding");
        }

        ProcessedImage processed;
        try
        {
            await using var stream = logo.OpenReadStream();
            processed = await images.ProcessAsync(stream, new ImageProcessingOptions { MaxWidth = 512, MaxHeight = 160, MaxInputBytes = MaxLogoBytes }, cancellationToken);
        }
        catch (InvalidImageException ex)
        {
            TempData["ErrorMessage"] = ex.Message;
            return RedirectToPage(null, null, "branding");
        }

        var key = BlobKeys.New("logos", session.WorkspaceId, processed.Extension);
        await blobs.PutAsync(key, new MemoryStream(processed.Data), cancellationToken);
        var result = await workspaces.SetLogoAsync(session.WorkspaceId, session.UserId, key, cancellationToken);
        if (!result.Succeeded)
        {
            await blobs.DeleteAsync(key, cancellationToken);
            TempData["ErrorMessage"] = result.Error;
            return RedirectToPage(null, null, "branding");
        }

        if (result.Value is { } previous)
        {
            await blobs.DeleteAsync(previous, cancellationToken);
        }

        TempData["StatusMessage"] = l["Logo updated."].Value;
        return RedirectToPage(null, null, "branding");
    }

    public async Task<IActionResult> OnPostRemoveLogoAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var result = await workspaces.SetLogoAsync(session.WorkspaceId, session.UserId, null, cancellationToken);
        if (result is { Succeeded: true, Value: { } previous })
        {
            await blobs.DeleteAsync(previous, cancellationToken);
        }

        TempData["StatusMessage"] = l["Logo removed."].Value;
        return RedirectToPage(null, null, "branding");
    }

    /// <summary>SEC-16: binds the workspace to the owner's own Microsoft organisation (never one typed in).</summary>
    public async Task<IActionResult> OnPostBindTenantAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { Role: WorkspaceRole.Owner } session || !microsoft.IsConfigured)
        {
            return Forbid();
        }

        var user = await users.GetUserAsync(User);
        var tenant = user is null ? null : await microsoft.GetLinkedTenantAsync(user);
        if (tenant is null || !EntraTenants.IsOrganisation(tenant))
        {
            TempData["ErrorMessage"] = l["Link your work or school Microsoft account on your profile first."].Value;
            return RedirectToPage();
        }

        if (!microsoft.IsTenantAllowed(tenant))
        {
            TempData["ErrorMessage"] = l["Your Microsoft organisation isn't allowed to sign in to this Nabu server."].Value;
            return RedirectToPage();
        }

        var result = await workspaces.SetEntraTenantAsync(session.WorkspaceId, session.UserId, tenant, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded
            ? l["People from your Microsoft organisation can now join this workspace."].Value
            : result.Error;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostUnbindTenantAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { Role: WorkspaceRole.Owner } session)
        {
            return Forbid();
        }

        var result = await workspaces.SetEntraTenantAsync(session.WorkspaceId, session.UserId, null, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded
            ? l["People from your Microsoft organisation now need an invitation to join."].Value
            : result.Error;
        return RedirectToPage();
    }

    /// <summary>ADM-10: queues a test email to the signed-in admin and returns a token for polling its status.</summary>
    public async Task<IActionResult> OnPostTestEmailAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return Forbid();
        }

        var user = await users.GetUserAsync(User);
        if (user?.Email is not { } to)
        {
            return Forbid();
        }

        Guid jobId;
        using (CultureScope.For(user.Culture))
        {
            jobId = emailQueue.Queue(EmailTemplates.TestEmail(l, to, emailSettings.Provider));
        }

        await db.SaveChangesAsync(cancellationToken);
        var token = Protector.Protect(string.Create(CultureInfo.InvariantCulture, $"{jobId:N}:{session.UserId:N}"), TestTokenLifetime);
        return new JsonResult(new { token, to });
    }

    /// <summary>
    /// BRD-01 (ADR 0075): the warning for a colour as it is being chosen, worked out by the server's own contrast code,
    /// so the page and the app never disagree. It warns; saving is not stopped.
    /// </summary>
    public async Task<IActionResult> OnGetContrastAsync(string? colour, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true })
        {
            return NotFound();
        }

        return new JsonResult(new { warning = ContrastWarning(colour) });
    }

    private string? ContrastWarning(string? colour)
    {
        if (Branding.NormaliseColour(colour, out var valid) is not { } normalised || !valid || Branding.ReadsOnWhite(normalised))
        {
            return null;
        }

        var ratio = Branding.FormatRatio(Branding.Contrast(normalised, "#ffffff"), CultureInfo.CurrentCulture);
        return l["Text in this colour has a contrast of {0}:1 with white, less than the 4.5:1 that WCAG asks for. Nabu uses a darker shade of it wherever text has to be read, in the app and in exports. You can still save it.", ratio];
    }

    /// <summary>Status of a test email queued by this user: queued, sending, sent, retrying or failed (with the error).</summary>
    public async Task<IActionResult> OnGetTestEmailStatusAsync(string? token, CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session || !TryReadToken(token, session.UserId, out var jobId))
        {
            return NotFound();
        }

        var job = await db.Jobs.AsNoTracking().Where(j => j.Id == jobId)
            .Select(j => new { j.Status, j.Attempts, j.LastError }).SingleOrDefaultAsync(cancellationToken);
        if (job is null)
        {
            return NotFound();
        }

        var status = job.Status switch
        {
            JobStatus.Succeeded => "sent",
            JobStatus.Failed => "failed",
            JobStatus.Running => "sending",
            _ when job.Attempts > 0 => "retrying",
            _ => "queued",
        };
        return new JsonResult(new { status, error = job.Status == JobStatus.Succeeded ? null : job.LastError });
    }

    private ITimeLimitedDataProtector Protector => dataProtection.CreateProtector("Nabu.EmailTest.v1").ToTimeLimitedDataProtector();

    private bool TryReadToken(string? token, Guid userId, out Guid jobId)
    {
        jobId = Guid.Empty;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        try
        {
            var parts = Protector.Unprotect(token).Split(':');
            return parts.Length == 2 && Guid.TryParseExact(parts[1], "N", out var owner) && owner == userId && Guid.TryParseExact(parts[0], "N", out jobId);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private async Task<Core.Workspaces.Workspace?> LoadAsync(CancellationToken cancellationToken)
    {
        if (await current.GetAsync(cancellationToken) is not { IsAdmin: true } session)
        {
            return null;
        }

        var workspace = await workspaces.FindWorkspaceAsync(session.WorkspaceId, cancellationToken);
        LogoUrl = workspace?.LogoBlobKey is { } key ? media.CreateUrl(key) : null;
        IsOwner = session.Role == WorkspaceRole.Owner;
        BoundTenantId = workspace?.EntraTenantId;
        RequireTwoFactor = workspace?.RequireTwoFactor == true;
        AllowPublicLinks = workspace?.AllowPublicLinks != false;
        AllowGuests = workspace?.AllowGuests != false;
        RequirePublicLinkPassword = workspace?.RequirePublicLinkPassword == true;
        MaxLinkExpiryDays = workspace?.MaxLinkExpiryDays;
        LinksOutsidePolicy = await sharing.CountLinksOutsidePolicyAsync(session.WorkspaceId, cancellationToken);
        EmbedSitesText ??= workspace?.EmbedOrigins;
        AnalyticsMode = workspace?.AnalyticsMode ?? default;
        BrandColour ??= workspace?.BrandColour;
        BrandContrastWarning = ContrastWarning(BrandColour);
        ExportFooter ??= workspace?.ExportFooter;
        if (!string.Equals(Request.Query["handler"], "Branding", StringComparison.OrdinalIgnoreCase))
        {
            ShowNabuCredit = workspace?.ShowNabuCredit != false;
        }
        Guests = await workspaces.CountGuestsAsync(session.WorkspaceId, cancellationToken);
        var now = DateTime.UtcNow;
        var links = await db.ShareLinks.AsNoTracking()
            .Where(x => x.RevokedUtc == null && (x.ExpiresUtc == null || x.ExpiresUtc > now)
                && (db.Guides.Any(g => g.Id == x.GuideId && g.WorkspaceId == session.WorkspaceId) || db.Pages.Any(p => p.Id == x.PageId && p.WorkspaceId == session.WorkspaceId)))
            .GroupBy(x => x.Access).Select(g => new { Access = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        ActiveLinks = (links.Sum(x => x.Count), links.Where(x => x.Access == LinkAccess.Anyone).Sum(x => x.Count));
        MembersWithoutTwoFactor = localAccounts.Value.Enabled ? await workspaces.CountMembersWithoutTwoFactorAsync(session.WorkspaceId, cancellationToken) : 0;
        if (IsOwner && microsoft.IsConfigured && await users.GetUserAsync(User) is { } user
            && await microsoft.GetLinkedTenantAsync(user) is { } tenant && EntraTenants.IsOrganisation(tenant))
        {
            OwnTenantId = tenant;
        }

        return workspace;
    }
}

public sealed class SettingsInput
{
    [Required]
    [StringLength(Core.Workspaces.Workspace.NameMaxLength)]
    [Display(Name = "Workspace name")]
    public string Name { get; set; } = string.Empty;

    [Display(Name = "Default access for new share links")]
    public LinkAccess DefaultLinkAccess { get; set; } = LinkAccess.Workspace;

    /// <summary>GEN-05 (ADR 0033): new guides start with each screenshot cropped to the area around what was clicked.</summary>
    [Display(Name = "Zoom screenshots to what was clicked")]
    public bool AutoZoom { get; set; }
}
