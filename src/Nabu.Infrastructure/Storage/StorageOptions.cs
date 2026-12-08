using System.ComponentModel.DataAnnotations;

namespace Nabu.Infrastructure.Storage;

/// <summary>DEP-06 / SEC-10: where blobs live and whether they are encrypted at rest.</summary>
public sealed class StorageOptions : IValidatableObject
{
    public const string SectionName = "Storage";

    public const string LocalDisk = "LocalDisk";
    public const string AzureBlobProvider = "AzureBlob";

    /// <summary>DEP-06 (ADR 0050): <c>LocalDisk</c> (a folder, a Docker volume in production) or <c>AzureBlob</c>.</summary>
    public string Provider { get; set; } = LocalDisk;

    /// <summary>Root folder for the local-disk store; a Docker volume in production.</summary>
    [Required]
    public string RootPath { get; set; } = "data/blobs";

    /// <summary>DEP-06: where blobs go when <see cref="Provider"/> is <c>AzureBlob</c>.</summary>
    public AzureBlobOptions AzureBlob { get; set; } = new();

    public BlobEncryptionOptions Encryption { get; set; } = new();

    /// <summary>
    /// LIB-08 (ADR 0031): how many days deleted guides and folders stay in the trash, where they can be restored, before
    /// they are removed for good, for workspaces whose admins have not chosen their own number of days.
    /// </summary>
    [Range(0, 3650)]
    public int DeletedGuideRetentionDays { get; set; } = 30;

    public bool IsLocalDisk => string.Equals(Provider, LocalDisk, StringComparison.OrdinalIgnoreCase);

    public bool IsAzureBlob => string.Equals(Provider, AzureBlobProvider, StringComparison.OrdinalIgnoreCase);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IsLocalDisk && !IsAzureBlob)
        {
            yield return new ValidationResult(
                $"Storage:Provider '{Provider}' is not supported. Use 'LocalDisk' or 'AzureBlob'.", [nameof(Provider)]);
        }

        if (IsAzureBlob && !AzureBlob.IsConfigured)
        {
            yield return new ValidationResult(
                "Storage:Provider is AzureBlob, so set Storage:AzureBlob:ServiceUri (with the server's Azure identity) or " +
                "Storage:AzureBlob:ConnectionString (a secret: supply it as the environment variable Storage__AzureBlob__ConnectionString or a Docker secret).",
                ["AzureBlob"]);
        }

        if (Encryption.Enabled && !BlobEncryptionOptions.TryDecodeKey(Encryption.Key, out _))
        {
            yield return new ValidationResult(
                "Storage:Encryption:Enabled is true, so Storage:Encryption:Key must be a base64-encoded 32-byte key. " +
                "Generate one with: openssl rand -base64 32. Supply it as the environment variable Storage__Encryption__Key or a Docker secret.",
                ["Encryption.Key"]);
        }
    }
}

public sealed class BlobEncryptionOptions
{
    /// <summary>SEC-10: encrypt every blob with AES-256-GCM before it reaches the disk.</summary>
    public bool Enabled { get; set; }

    /// <summary>Base64-encoded 256-bit key. Secret: never commit a value (supplied by environment variable or Docker secret).</summary>
    public string Key { get; set; } = string.Empty;

    public static bool TryDecodeKey(string? value, out byte[] key)
    {
        key = [];
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            key = Convert.FromBase64String(value.Trim());
            return key.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
