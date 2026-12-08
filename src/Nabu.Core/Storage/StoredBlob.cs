namespace Nabu.Core.Storage;

/// <summary>
/// ADR 0027: the registry of content-addressed blobs (<c>sha256/…</c>). A blob is registered, or its registration
/// renewed, before it is written and before any row refers to it; the clean-up deletes a blob only while holding a
/// lock on its registration, and only once nothing has referred to it for a grace period. Several steps (later
/// versions and pages) can share one blob, so deleting a step never deletes its image directly.
/// </summary>
public sealed class StoredBlob
{
    public string Key { get; set; } = string.Empty;

    public long Length { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>When the clean-up first found nothing referring to it; cleared whenever it is stored again.</summary>
    public DateTime? OrphanedUtc { get; set; }
}
