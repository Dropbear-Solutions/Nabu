using Nabu.Core.Permissions;
using Nabu.Core.Workspaces;

namespace Nabu.Core.Guides;

/// <summary>SHR-01: what a share with a person allows.</summary>
public enum SharePermission
{
    View = 1,
    Edit = 2,
}

/// <summary>
/// SHR-02: a link to a guide's read-only viewer. Only a SHA-256 hash of the token is used for look-ups; the token
/// itself is kept encrypted with Data Protection so that people who can share the guide can copy the link again.
/// SHR-04 and SHR-05 (ADR 0060): a link can ask for a password, and can stop working at a set time. ADR 0074: a link
/// is to a guide or to a page: exactly one of <see cref="GuideId"/> and <see cref="PageId"/> is set.
/// </summary>
public sealed class ShareLink
{
    public const int PasswordMinLength = 8;
    public const int PasswordMaxLength = 128;
    public const int PasswordHashMaxLength = 200;
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid? GuideId { get; set; }

    /// <summary>ADR 0074: the page the link opens, for a link to a page.</summary>
    public Guid? PageId { get; set; }

    /// <summary>The guide or page the link opens.</summary>
    public ItemRef Item => PageId is { } page ? ItemRef.Page(page) : ItemRef.Guide(GuideId ?? Guid.Empty);

    public byte[] TokenHash { get; set; } = [];

    public string TokenProtected { get; set; } = string.Empty;

    public LinkAccess Access { get; set; }

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime? RevokedUtc { get; set; }

    /// <summary>SHR-04: the password visitors must give, hashed (ASP.NET Core Identity's PBKDF2 hasher); null for none.</summary>
    public string? PasswordHash { get; set; }

    /// <summary>SHR-04: changes with every new password, so links visitors unlocked with an earlier one lock again.</summary>
    public Guid? PasswordStamp { get; set; }

    /// <summary>SHR-05: when the link stops working; null for never.</summary>
    public DateTime? ExpiresUtc { get; set; }

    /// <summary>
    /// SHR-06 (ADR 0075): sites that may show the guide through this link, in addition to the workspace's
    /// (<see cref="Workspace.EmbedOrigins"/>), as origins one per line (<see cref="EmbedSites"/>); null for none.
    /// </summary>
    public string? EmbedOrigins { get; set; }

    public const int EmbedOriginsMaxLength = Workspace.EmbedOriginsMaxLength;

    public bool IsActive => RevokedUtc is null;

    public bool IsExpired(DateTime now) => ExpiresUtc is { } expires && expires <= now;
}
