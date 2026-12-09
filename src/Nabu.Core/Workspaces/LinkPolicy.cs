namespace Nabu.Core.Workspaces;

/// <summary>
/// ADM-03 and SHR-05 (ADR 0075): a workspace's rules for share links. <see cref="RequirePublicLinkPassword"/>: a link
/// anyone can open must ask for a password. <see cref="MaxExpiryDays"/>: every link stops working at most that many
/// days after the day it was set, counted in the person's time zone; null for no limit. The rules apply when a link
/// is made, when it is opened to anyone, and when its password or expiry changes; links made before stay as they
/// are, and the settings page counts those that do not meet them. Kept apart from guides so that any kind of item
/// with share links uses the same rules.
/// </summary>
public sealed record LinkPolicy(bool RequirePublicLinkPassword, int? MaxExpiryDays)
{
    /// <summary>The longest limit a workspace can set: ten years, as long as any link's expiry can be.</summary>
    public const int MaxDays = 3650;

    public static LinkPolicy None { get; } = new(false, null);

    public static LinkPolicy For(Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return new LinkPolicy(workspace.RequirePublicLinkPassword, workspace.MaxLinkExpiryDays);
    }

    /// <summary>Whether <paramref name="days"/> is a limit a workspace can set: none, or 1 to <see cref="MaxDays"/>.</summary>
    public static bool IsValidMaxExpiryDays(int? days) => days is null or (>= 1 and <= MaxDays);

    public bool IsNone => !RequirePublicLinkPassword && MaxExpiryDays is null;

    /// <summary>Whether a link with <paramref name="access"/> must ask for a password.</summary>
    public bool NeedsPassword(LinkAccess access) => RequirePublicLinkPassword && access == LinkAccess.Anyone;

    /// <summary>
    /// The latest a link may stop working, judged without knowing the time zone of whoever set it: the end of the
    /// last allowed day is never more than <see cref="MaxExpiryDays"/> + 1 days away, in any time zone. Null for no
    /// limit.
    /// </summary>
    public DateTime? LatestExpiryUtc(DateTime nowUtc) => MaxExpiryDays is { } days ? nowUtc.AddDays(days + 1) : null;

    /// <summary>Whether a link that anyone can open (or not) with or without a password and expiry meets the rules now.</summary>
    public bool IsMetBy(LinkAccess access, bool hasPassword, DateTime? expiresUtc, DateTime nowUtc) =>
        (hasPassword || !NeedsPassword(access))
        && (LatestExpiryUtc(nowUtc) is not { } latest || (expiresUtc is { } expires && expires <= latest));
}
