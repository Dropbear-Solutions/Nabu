namespace Nabu.Infrastructure.Identity;

/// <summary>SEC-08 (ADR 0037): what an API token is. Stored as numbers: never renumber.</summary>
public enum ApiTokenKind
{
    /// <summary>A personal access token: acts as the person who made it, within the scopes they chose.</summary>
    Personal = 0,

    /// <summary>A workspace API key: acts as the key's own service account, a member of one workspace with a role.</summary>
    WorkspaceKey = 1,
}

/// <summary>
/// SEC-08 (ADR 0037): a personal access token or a workspace API key for the API. Only a hash of the secret is stored;
/// <see cref="Prefix"/> is the start of the token, shown so people can tell their tokens apart.
/// </summary>
public sealed class ApiToken
{
    public const int NameMaxLength = 100;

    public const int PrefixMaxLength = 16;

    public const int ScopesMaxLength = 400;

    public Guid Id { get; set; } = Guid.CreateVersion7();

    public ApiTokenKind Kind { get; set; }

    /// <summary>Who the token acts as: the person (<see cref="ApiTokenKind.Personal"/>) or the key's service account.</summary>
    public Guid UserId { get; set; }

    /// <summary>A workspace key's workspace; for a personal token, the one workspace it is limited to, or null for all of the person's.</summary>
    public Guid? WorkspaceId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Prefix { get; set; } = string.Empty;

    /// <summary>SHA-256 of the whole token.</summary>
    public byte[] TokenHash { get; set; } = [];

    /// <summary>The scopes the token may use, separated by spaces (such as <c>guides:read guides:write</c>).</summary>
    public string Scopes { get; set; } = string.Empty;

    public Guid CreatedByUserId { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>When the token stops working; null only for a workspace key made to never expire.</summary>
    public DateTime? ExpiresUtc { get; set; }

    public DateTime? LastUsedUtc { get; set; }

    public DateTime? RevokedUtc { get; set; }
}
