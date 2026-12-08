using System.Security.Claims;

namespace Nabu.Web.Accounts;

/// <summary>Claims Nabu adds to the sign-in cookie.</summary>
public static class NabuClaimTypes
{
    public const string DisplayName = "nabu:display_name";
    public const string Culture = "nabu:culture";
    public const string TimeZone = "nabu:time_zone";
    public const string ColourMode = "nabu:colour_mode";
}

public static class ClaimsPrincipalExtensions
{
    /// <summary>
    /// The signed-in user's ID: the Identity cookie's name identifier, or the <c>sub</c> claim of an access token
    /// issued to the browser extension (SEC-09).
    /// </summary>
    public static Guid? FindUserId(this ClaimsPrincipal principal) =>
        principal?.Identity?.IsAuthenticated == true
        && Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub"), out var id) ? id : null;

    public static Guid GetUserId(this ClaimsPrincipal principal) =>
        principal.FindUserId() ?? throw new InvalidOperationException("The request is not authenticated.");

    public static string GetDisplayName(this ClaimsPrincipal principal) =>
        principal?.FindFirstValue(NabuClaimTypes.DisplayName) is { Length: > 0 } name ? name : principal?.FindFirstValue(ClaimTypes.Email) ?? string.Empty;

    /// <summary>BRD-06: this person's colour mode; visitors who are not signed in follow their device.</summary>
    public static Nabu.Core.Accounts.ColourMode GetColourMode(this ClaimsPrincipal principal) =>
        Enum.TryParse<Nabu.Core.Accounts.ColourMode>(principal?.FindFirstValue(NabuClaimTypes.ColourMode), out var mode) && Enum.IsDefined(mode)
            ? mode
            : Nabu.Core.Accounts.ColourMode.System;

    /// <summary>L10N-06: the IANA time zone dates are shown in for this person (USR-01), or UTC.</summary>
    public static string GetTimeZoneId(this ClaimsPrincipal principal) =>
        principal?.FindFirstValue(NabuClaimTypes.TimeZone) is { Length: > 0 } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out _) ? id : "UTC";

    /// <summary>
    /// LIB-05: the UTC time at which <paramref name="date"/> starts in the user's time zone (USR-01), falling back to
    /// UTC. A start of day that does not exist there (a clock change at midnight) moves to the first time that does.
    /// </summary>
    public static DateTime StartOfUserDayUtc(this ClaimsPrincipal principal, DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var id = principal?.FindFirstValue(NabuClaimTypes.TimeZone);
        if (id is null || !TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
        {
            return DateTime.SpecifyKind(local, DateTimeKind.Utc);
        }

        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(15);
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>Converts a UTC time to the user's time zone (USR-01), falling back to UTC.</summary>
    public static DateTime ToUserTime(this ClaimsPrincipal principal, DateTime utc)
    {
        var id = principal?.FindFirstValue(NabuClaimTypes.TimeZone);
        return id is not null && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone)
            : utc;
    }
}
