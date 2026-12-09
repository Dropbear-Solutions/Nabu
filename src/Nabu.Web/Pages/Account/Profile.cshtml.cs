using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Nabu.Core.Events;
using Nabu.Core.Imaging;
using Nabu.Core.Storage;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Media;
using Nabu.Web.Accounts;
using Nabu.Web.Security;

namespace Nabu.Web.Pages.Account;

/// <summary>USR-01: name, avatar, time zone and language.</summary>
[RequestSizeLimit(MaxUploadBytes + 64 * 1024)]
[RequestFormLimits(MultipartBodyLengthLimit = MaxUploadBytes + 64 * 1024)]
[EnableRateLimiting(RateLimits.Upload)]
public sealed class ProfileModel(
    UserManager<NabuUser> users,
    SignInManager<NabuUser> signIn,
    IImageProcessor images,
    IBlobStore blobs,
    MediaUrlSigner media,
    MicrosoftAccountService microsoft,
    ExternalAccountService external,
    PersonalDataService personalData,
    RecentSignIn recent,
    IStringLocalizer<SharedResource> l) : PageModel
{
    private const int MaxUploadBytes = 5 * 1024 * 1024;

    [BindProperty]
    public ProfileInput Input { get; set; } = new();

    public string Email { get; private set; } = string.Empty;

    public string? AvatarUrl { get; private set; }

    public bool HasPassword { get; private set; }

    /// <summary>SEC-03: two-factor sign-in is on for this account.</summary>
    public bool TwoFactorEnabled { get; private set; }

    /// <summary>SEC-16: Microsoft sign-in is set up on this server.</summary>
    public bool MicrosoftConfigured => microsoft.IsConfigured;

    public bool MicrosoftLinked { get; private set; }

    /// <summary>SEC-04: the other OpenID Connect providers switched on, and which of them are linked.</summary>
    public IReadOnlyList<ExternalProvider> Providers => external.Providers;

    public IReadOnlySet<string> LinkedProviders { get; private set; } = new HashSet<string>();

    /// <summary>ADM-09: what stands in the way of deleting the account, if anything.</summary>
    public IReadOnlyList<string> ErasureBlockers { get; private set; } = [];

    /// <summary>ADM-09 (ADRs 0044, 0075): the person's own data, as a zip of one JSON file and their own files.</summary>
    public async Task<IActionResult> OnGetDownloadDataAsync(CancellationToken cancellationToken)
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Profile"));
        }

        if (User.FindUserId() is not { } userId)
        {
            return Challenge();
        }

        Response.ContentType = "application/zip";
        Response.Headers.ContentDisposition = $"attachment; filename=\"nabu-my-data-{DateTime.UtcNow:yyyyMMdd}.zip\"";
        Response.Headers.CacheControl = "no-store";
        await personalData.ExportAsync(userId, Response.Body, cancellationToken);
        return new EmptyResult();
    }

    /// <summary>
    /// ADM-09 (ADR 0044): deletes the account: the person types their email to confirm; it is then anonymised and they
    /// are signed out. Refused while they own guides or are a workspace's only owner.
    /// </summary>
    public async Task<IActionResult> OnPostDeleteAccountAsync(string? confirmEmail, CancellationToken cancellationToken)
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Profile"));
        }

        if (await users.GetUserAsync(User) is not { } user)
        {
            return Challenge();
        }

        if (!string.Equals(confirmEmail?.Trim(), user.Email, StringComparison.OrdinalIgnoreCase))
        {
            TempData["ErrorMessage"] = l["Type your own email address to confirm."].Value;
            return RedirectToPage(null, null, "your-data");
        }

        var result = await personalData.EraseAsync(user.Id, user.Id, UserErased.ByThemselves, byWorkspaceOwnerOf: null, cancellationToken);
        if (!result.Succeeded)
        {
            TempData["ErrorMessage"] = result.Error;
            return RedirectToPage(null, null, "your-data");
        }

        await signIn.SignOutAsync();
        ClearSiteData.Add(Response);
        TempData["StatusMessage"] = l["Your account was deleted."].Value;
        return RedirectToPage("/Account/Login");
    }

    public async Task<IActionResult> OnGetAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        Input = new ProfileInput { DisplayName = user.DisplayName, TimeZone = user.TimeZone, Culture = user.Culture };
        await LoadAsync(user);
        return Page();
    }

    /// <summary>SEC-16: links a Microsoft account to the signed-in account (never by matching email).</summary>
    public async Task<IActionResult> OnPostLinkMicrosoftAsync()
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Profile"));
        }

        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (!microsoft.IsConfigured)
        {
            return NotFound();
        }

        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        var callback = Url.Page("/Account/Profile", pageHandler: "LinkMicrosoftCallback");
        var properties = signIn.ConfigureExternalAuthenticationProperties(MicrosoftSignIn.Scheme, callback, user.Id.ToString());
        return Challenge(properties, MicrosoftSignIn.Scheme);
    }

    public async Task<IActionResult> OnGetLinkMicrosoftCallbackAsync(CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        var result = await microsoft.LinkAsync(user, cancellationToken);
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded
            ? l["Your Microsoft account is linked. You can now sign in with Microsoft."].Value
            : result.Error;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostUnlinkMicrosoftAsync()
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Profile"));
        }

        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        var result = await microsoft.UnlinkAsync(user);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Your Microsoft account is unlinked."].Value : result.Error;
        return RedirectToPage();
    }

    /// <summary>SEC-04: links an account at another provider to the signed-in account (never by matching email).</summary>
    public async Task<IActionResult> OnPostLinkProviderAsync(string? provider)
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Profile"));
        }

        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (external.Find(provider) is not { } chosen)
        {
            return NotFound();
        }

        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        var callback = Url.Page("/Account/Profile", pageHandler: "LinkProviderCallback", values: new { provider = chosen.Id });
        var properties = signIn.ConfigureExternalAuthenticationProperties(chosen.Scheme, callback, user.Id.ToString());
        return Challenge(properties, chosen.Scheme);
    }

    public async Task<IActionResult> OnGetLinkProviderCallbackAsync(string? provider, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (external.Find(provider) is not { } chosen)
        {
            return NotFound();
        }

        var result = await external.LinkAsync(user, chosen, cancellationToken);
        await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded
            ? l["Your {0} account is linked. You can now sign in with {0}.", chosen.DisplayName].Value
            : result.Error;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostUnlinkProviderAsync(string? provider)
    {
        // NFR-09 (ADR 0073, ASVS 7.5): this needs a recent sign-in.
        if (!await recent.IsRecentAsync(HttpContext))
        {
            return RecentSignIn.SignInAgain(this, Url.Page("/Account/Profile"));
        }

        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (external.Find(provider) is not { } chosen)
        {
            return NotFound();
        }

        var result = await external.UnlinkAsync(user, chosen);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Your {0} account is unlinked.", chosen.DisplayName].Value : result.Error;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (!TimeZones.IsSupported(Input.TimeZone))
        {
            ModelState.AddModelError("Input.TimeZone", l["Choose a time zone from the list."]);
        }

        if (!Cultures.IsSupported(Input.Culture))
        {
            ModelState.AddModelError("Input.Culture", l["Choose a language from the list."]);
        }

        if (!ModelState.IsValid)
        {
            await LoadAsync(user);
            return Page();
        }

        user.DisplayName = Input.DisplayName.Trim();
        user.TimeZone = Input.TimeZone;
        user.Culture = Input.Culture;
        await users.UpdateAsync(user);
        await signIn.RefreshSignInAsync(user);
        TempData["StatusMessage"] = l["Your profile has been saved."].Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostAvatarAsync(IFormFile? avatar, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (avatar is null || avatar.Length == 0)
        {
            TempData["ErrorMessage"] = l["Choose an image to upload."].Value;
            return RedirectToPage();
        }

        ProcessedImage processed;
        try
        {
            await using var stream = avatar.OpenReadStream();
            processed = await images.ProcessAsync(stream, new ImageProcessingOptions { MaxWidth = 256, MaxHeight = 256, SquareCrop = true, MaxInputBytes = MaxUploadBytes }, cancellationToken);
        }
        catch (InvalidImageException ex)
        {
            TempData["ErrorMessage"] = ex.Message;
            return RedirectToPage();
        }

        var key = BlobKeys.New("avatars", user.Id, processed.Extension);
        await blobs.PutAsync(key, new MemoryStream(processed.Data), cancellationToken);
        var previous = user.AvatarBlobKey;
        user.AvatarBlobKey = key;
        await users.UpdateAsync(user);
        if (previous is not null)
        {
            await blobs.DeleteAsync(previous, cancellationToken);
        }

        TempData["StatusMessage"] = l["Your picture has been updated."].Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRemoveAvatarAsync(CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Challenge();
        }

        if (user.AvatarBlobKey is { } previous)
        {
            user.AvatarBlobKey = null;
            await users.UpdateAsync(user);
            await blobs.DeleteAsync(previous, cancellationToken);
        }

        TempData["StatusMessage"] = l["Your picture has been removed."].Value;
        return RedirectToPage();
    }

    private async Task LoadAsync(NabuUser user)
    {
        Email = user.Email ?? string.Empty;
        AvatarUrl = user.AvatarBlobKey is null ? null : media.CreateUrl(user.AvatarBlobKey);
        HasPassword = await users.HasPasswordAsync(user);
        TwoFactorEnabled = await users.GetTwoFactorEnabledAsync(user);
        MicrosoftLinked = (await users.GetLoginsAsync(user)).Any(info => info.LoginProvider == MicrosoftSignIn.Scheme);
        LinkedProviders = await external.LinkedAsync(user);
        ErasureBlockers = (await personalData.CheckAsync(user.Id, byWorkspaceOwnerOf: null, HttpContext.RequestAborted)).Blockers;
    }
}

public sealed class ProfileInput
{
    [Required]
    [StringLength(NabuUser.DisplayNameMaxLength)]
    [Display(Name = "Name")]
    public string DisplayName { get; set; } = string.Empty;

    [Required]
    [Display(Name = "Time zone")]
    public string TimeZone { get; set; } = "UTC";

    [Required]
    [Display(Name = "Language and region")]
    public string Culture { get; set; } = Cultures.Default;
}
