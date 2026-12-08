using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Nabu.Core.Notifications;
using Nabu.Infrastructure.Identity;
using Nabu.Infrastructure.Notifications;
using Nabu.Web.Accounts;

namespace Nabu.Web.Pages.Account;

/// <summary>
/// COL-06 (ADR 0041): the person's notifications, newest first, a page at a time (all, or only the unread ones), with
/// "Mark all as read"; and how they are emailed about each type: at once, in the daily digest, or never. Every
/// notification email links here ("Manage notifications").
/// </summary>
public sealed class NotificationsModel(
    NotificationService notifications,
    UserManager<NabuUser> users,
    IOptions<NotificationOptions> options,
    IStringLocalizer<SharedResource> l) : PageModel
{
    public const int PageSize = 20;

    [BindProperty(SupportsGet = true, Name = "p")]
    public int PageNumber { get; set; } = 1;

    [BindProperty(SupportsGet = true, Name = "unread")]
    public bool UnreadOnly { get; set; }

    /// <summary>The email choice for each type, as the form sends it.</summary>
    [BindProperty]
    public List<PreferenceInput> Choices { get; set; } = [];

    public NotificationPage Listing { get; private set; } = new([], 1, PageSize, false, 0);

    public IReadOnlyList<NotificationPreferenceView> Preferences { get; private set; } = [];

    /// <summary>Whether Nabu can email the person at all (an account with a confirmed address).</summary>
    public bool CanBeEmailed { get; private set; }

    public int DigestHour => options.Value.DigestHour;

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        Listing = await notifications.ListAsync(userId, UnreadOnly, PageNumber, PageSize, cancellationToken);
        Preferences = await notifications.GetPreferencesAsync(userId, cancellationToken);
        CanBeEmailed = await users.FindByIdAsync(userId.ToString()) is { EmailConfirmed: true, Email: not null };
    }

    public async Task<IActionResult> OnPostPreferencesAsync(CancellationToken cancellationToken)
    {
        var choices = new Dictionary<string, NotificationEmail>(StringComparer.Ordinal);
        foreach (var choice in Choices.Where(c => c.Type is not null && c.Email is not null))
        {
            choices[choice.Type!] = choice.Email!.Value;
        }

        var result = await notifications.SetPreferencesAsync(User.GetUserId(), choices, cancellationToken);
        TempData[result.Succeeded ? "StatusMessage" : "ErrorMessage"] = result.Succeeded ? l["Your email settings are saved."].Value : result.Error;
        return RedirectToPage(new { p = PageNumber > 1 ? PageNumber : (int?)null, unread = UnreadOnly ? true : (bool?)null });
    }

    public async Task<IActionResult> OnPostReadAllAsync(CancellationToken cancellationToken)
    {
        var marked = await notifications.MarkAllReadAsync(User.GetUserId(), cancellationToken);
        TempData["StatusMessage"] = (marked == 0 ? l["You have no unread notifications."] : l["All your notifications are marked as read."]).Value;
        return RedirectToPage(new { unread = UnreadOnly ? true : (bool?)null });
    }

    public sealed class PreferenceInput
    {
        public string? Type { get; set; }

        public NotificationEmail? Email { get; set; }
    }
}
